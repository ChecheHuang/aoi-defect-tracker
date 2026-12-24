using AoiTracker.Api.Background;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Inbox;

public sealed class InboxOptions
{
    public const string Section = "Inbox";

    /// <summary>機台丟檔案的共用資料夾。沒設定就不啟用自動匯入。</summary>
    public string? Path { get; set; }
    /// <summary>多久掃一次。</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>大小與修改時間連續這麼久沒變，才當成寫完。</summary>
    public TimeSpan StableFor { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>影像比 CSV 早到時，最多等這麼久；還找不到面板就搬進 failed。</summary>
    public TimeSpan ImageWaitFor { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>0 byte 的檔案連續這麼久沒變，才當成空檔搬進 failed。</summary>
    public TimeSpan EmptyFileGrace { get; set; } = TimeSpan.FromMinutes(1);

    public bool IsEnabled => !string.IsNullOrWhiteSpace(Path);
}

/// <summary>
/// 模擬產線：機台把 CSV（與選用的瑕疵影像）丟進共用資料夾，這個背景服務定期掃描並匯入，
/// 處理完搬到 processed／failed，旁邊放一份報告。
/// 用輪詢而不是 FileSystemWatcher：Docker Desktop 從 Windows 掛進容器的資料夾、網路磁碟都收不到檔案變更事件，
/// 輪詢在哪裡都可靠，幾秒的延遲對「一批檢測完才吐一份檔」的情境無所謂。
/// </summary>
public sealed class InboxWorker(IServiceScopeFactory scopes, IOptions<InboxOptions> options, TimeProvider clock, ILogger<InboxWorker> logger)
    : BackgroundService
{
    // 只有這個 worker 自己讀寫，而且一次只跑一輪
    private IReadOnlyDictionary<string, InboxObservation> _observations = new Dictionary<string, InboxObservation>();

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.IsEnabled)
        {
            logger.LogInformation("沒有設定 Inbox:Path，不啟用機台自動匯入");
            return Task.CompletedTask;
        }

        var root = System.IO.Path.GetFullPath(settings.Path!);
        Directory.CreateDirectory(System.IO.Path.Combine(root, InboxFiles.ProcessedFolder));
        Directory.CreateDirectory(System.IO.Path.Combine(root, InboxFiles.FailedFolder));
        logger.LogInformation("機台自動匯入：每 {Seconds} 秒掃描 {Root}", settings.PollInterval.TotalSeconds, root);

        return WorkerLoop.RunAsync(
            processOneAsync: async ct =>
            {
                await ScanOnceAsync(root: root, settings: settings, ct: ct);
                return false;
            },
            waitAsync: ct => Task.Delay(settings.PollInterval, ct),
            logger: logger,
            name: "自動匯入",
            stoppingToken: stoppingToken);
    }

    private async Task ScanOnceAsync(string root, InboxOptions settings, CancellationToken ct)
    {
        var snapshots = new DirectoryInfo(root)
            .EnumerateFiles()
            .Select(f => new InboxFileSnapshot(Name: f.Name, SizeBytes: f.Length, LastWriteUtc: f.LastWriteTimeUtc))
            .ToList();
        var scan = InboxFiles.Observe(
            previous: _observations, current: snapshots, nowUtc: clock.GetUtcNow().UtcDateTime,
            stableFor: settings.StableFor, emptyFileGrace: settings.EmptyFileGrace);
        _observations = scan.Observations;

        // 一次一個檔案依序處理：同時丟進來的幾個檔案不會互相搶同一批資料
        foreach (var file in scan.Ready)
        {
            try
            {
                await ProcessFileAsync(root: root, file: file, settings: settings, ct: ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 檔案層級的問題（被別的程式鎖住、沒有權限、處理到一半被別的實例搬走）只影響這一個檔案：
                // 留在收件夾下一輪再試，不擋後面的檔案。資料庫錯誤照常往外丟，整輪等一下再來
                logger.LogWarning(e, "收件夾的 {File} 這一輪處理不了，下一輪再試", file.Name);
            }
        }
    }

    private async Task ProcessFileAsync(string root, InboxReadyFile file, InboxOptions settings, CancellationToken ct)
    {
        var path = System.IO.Path.Combine(root, file.Name);
        if (!IsClosedByWriter(path)) return;

        InboxOutcome outcome;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<InboxProcessor>();
            outcome = file.Kind switch
            {
                InboxFileKind.Csv => await processor.ProcessCsvAsync(path, ct),
                InboxFileKind.Image => await processor.ProcessImageAsync(
                    path: path, firstSeenUtc: file.FirstSeenUtc, nowUtc: clock.GetUtcNow().UtcDateTime, waitForPanel: settings.ImageWaitFor, ct: ct),
                _ => InboxProcessor.Reject(name: file.Name, reason: InboxFiles.UnsupportedReason(file.Name)),
            };
        }
        if (outcome.Disposition == InboxDisposition.Retry) return;

        var folder = outcome.Disposition == InboxDisposition.Processed ? InboxFiles.ProcessedFolder : InboxFiles.FailedFolder;
        var archived = System.IO.Path.Combine(root, folder, InboxFiles.ArchivedName(name: file.Name, processedAtUtc: clock.GetUtcNow().UtcDateTime));
        // 先搬檔再寫報告：搬檔失敗（被鎖住、被別的實例搬走）時不會留下一份沒有檔案的報告，下一輪重試也不會越積越多。
        // 中斷在兩步之間的話，檔案已經在 processed／failed、只少了報告
        File.Move(path, archived, overwrite: false);
        await File.WriteAllTextAsync(archived + InboxFiles.ReportSuffix, outcome.Report, CancellationToken.None);
        _observations = _observations.Where(o => o.Key != file.Name).ToDictionary();
        logger.LogInformation("收件夾的 {File} 處理完，搬到 {Folder}", file.Name, folder);
    }

    // 機台（Windows 上）還開著檔案在寫的話，不允許共用的開啟會失敗：這一輪先跳過。Linux 沒有強制鎖，靠「一段時間沒變」判斷。
    // 只要求讀取權限：檔案可能是別的帳號建的（例如 docker cp 進來是 root），搬檔只需要資料夾的寫入權限
    private bool IsClosedByWriter(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException e)
        {
            logger.LogDebug(e, "{Path} 還有程式開著，下一輪再試", path);
            return false;
        }
    }
}
