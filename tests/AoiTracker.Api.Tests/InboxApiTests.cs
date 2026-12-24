using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AoiTracker.Api.Inbox;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 機台自動匯入：每個測試一個暫存的收件夾、一個開著自動匯入的 host（掃描間隔縮短）。
/// AI 初判交給主 factory 的 worker，這個 host 不跑自己的 AI worker。
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class InboxApiTests(ApiFixture fixture) : IAsyncLifetime
{
    private const string Header = "machine_code,panel_serial,inspected_at,verdict,defect_type\n";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    // 一張只有檔頭的 PNG：簽章 + IHDR（寬 64、高 48），後面接不同內容讓雜湊不同
    private static byte[] Png(string marker) =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 64, 0, 0, 0, 48, 8, 0, 0, 0, 0, 0, 0, 0, 0,
        .. Encoding.UTF8.GetBytes(marker),
    ];

    private readonly string _inbox = Path.Combine(Path.GetTempPath(), $"aoi-test-inbox-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient Qa { get; set; } = null!;

    private string Processed => Path.Combine(_inbox, InboxFiles.ProcessedFolder);
    private string Failed => Path.Combine(_inbox, InboxFiles.FailedFolder);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_inbox);
        _factory = fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.Configure<InboxOptions>(o =>
            {
                o.Path = _inbox;
                o.PollInterval = TimeSpan.FromMilliseconds(200);
                o.StableFor = TimeSpan.FromMilliseconds(300);
                o.ImageWaitFor = TimeSpan.FromSeconds(2);
            });
            ApiFixture.RemoveBackgroundWorkers(services);
        }));
        Qa = await fixture.ClientAsAsync("qa", _factory);
        fixture.Gemini.Reset(() => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.8));
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        if (Directory.Exists(_inbox)) Directory.Delete(_inbox, recursive: true);
    }

    private static string Csv(string date, params string[] rows) => Header + string.Join("\n", rows.Select(r => r.Replace("{d}", date))) + "\n";

    // 機台的做法：先寫暫存檔、寫完再改名，收件夾看到正式檔名時內容一定完整
    private void Drop(string name, string content) => Drop(name, Encoding.UTF8.GetBytes(content));

    private void Drop(string name, byte[] content)
    {
        var temp = Path.Combine(_inbox, name + ".tmp");
        File.WriteAllBytes(temp, content);
        File.Move(temp, Path.Combine(_inbox, name));
    }

    private static async Task<T> WaitUntil<T>(Func<T?> probe, string what) where T : class
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException($"等了 {WaitLimit.TotalSeconds} 秒：{what}");
    }

    // 封存檔名是「處理時間_原檔名」，旁邊還有一份「…原檔名.report.txt」
    private static string[] Archived(string folder, string name) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder).Where(f => Path.GetFileName(f).EndsWith($"_{name}", StringComparison.Ordinal)).Order().ToArray() : [];

    private Task<string> ArchivedFile(string folder, string name) =>
        WaitUntil(() => Archived(folder, name).FirstOrDefault(), $"{name} 搬進 {Path.GetFileName(folder)}");

    private async Task<JsonElement[]> BatchesNamed(string name) =>
        (await Qa.GetFromJsonAsync<JsonElement>("/api/batches")).EnumerateArray().Where(b => b.GetProperty("fileName").GetString() == name).ToArray();

    private async Task<JsonElement[]> Results(string date) =>
        (await Qa.GetFromJsonAsync<JsonElement>($"/api/results?from={date}&to={date}&pageSize=200")).GetProperty("items").EnumerateArray().ToArray();

    [Fact]
    public async Task 丟進收件夾的CSV自動匯入_搬到processed並留下報告_匯入紀錄標明自動匯入()
    {
        Drop("inbox-a.csv", Csv("2026-09-01", "AOI-01,P-INB-1,{d}T10:00:00,OK,", "AOI-01,P-INB-2,{d}T10:00:01,NG,Scratch", "AOI-99,P-INB-3,{d}T10:00:02,OK,"));

        var archived = await ArchivedFile(Processed, "inbox-a.csv");
        var report = await File.ReadAllTextAsync(archived + InboxFiles.ReportSuffix);
        var batch = Assert.Single(await BatchesNamed("inbox-a.csv"));

        Assert.False(File.Exists(Path.Combine(_inbox, "inbox-a.csv")));
        Assert.Contains("成功 2", report);
        Assert.Contains("第 4 行：未知的機台代碼：AOI-99", report);
        Assert.Equal("Inbox", batch.GetProperty("source").GetString());
        Assert.Equal(2, (await Results("2026-09-01")).Length);
    }

    [Fact]
    public async Task 同一份檔案再丟一次_認得是匯入過的_不再新增匯入紀錄()
    {
        // 等於程序在「寫進資料庫」之後、「搬走檔案」之前中斷，重啟後同一個檔案還在收件夾
        var csv = Csv("2026-09-02", "AOI-02,P-INB-REDO,{d}T10:00:00,OK,");
        Drop("inbox-redo.csv", csv);
        await ArchivedFile(Processed, "inbox-redo.csv");

        Drop("inbox-redo.csv", csv);
        var second = await WaitUntil(() => Archived(Processed, "inbox-redo.csv").ElementAtOrDefault(1), "第二份搬進 processed");

        Assert.Contains("先前已自動匯入", await File.ReadAllTextAsync(second + InboxFiles.ReportSuffix));
        Assert.Single(await BatchesNamed("inbox-redo.csv"));
    }

    [Fact]
    public async Task 一列都用不了的檔案_搬到failed並在報告寫原因()
    {
        Drop("inbox-bad.csv", "serial,time\nP1,2026-09-03\n");

        var archived = await ArchivedFile(Failed, "inbox-bad.csv");

        Assert.Contains("第一列必須是標題", await File.ReadAllTextAsync(archived + InboxFiles.ReportSuffix));
    }

    [Fact]
    public async Task 暫存檔不處理_改名成正式檔名後才匯入()
    {
        var temp = Path.Combine(_inbox, "inbox-slow.csv.part");
        await File.WriteAllTextAsync(temp, Csv("2026-09-04", "AOI-03,P-INB-SLOW,{d}T10:00:00,OK,"));

        // 掃描間隔 200 ms，等過好幾輪
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.True(File.Exists(temp));
        Assert.Empty(await Results("2026-09-04"));

        File.Move(temp, Path.Combine(_inbox, "inbox-slow.csv"));
        await ArchivedFile(Processed, "inbox-slow.csv");
        Assert.Single(await Results("2026-09-04"));
    }

    [Fact]
    public async Task 同時丟進好幾個檔案_依序全部匯入()
    {
        foreach (var i in Enumerable.Range(1, 4))
            Drop($"inbox-multi-{i}.csv", Csv("2026-09-05", $"AOI-0{i % 3 + 1},P-INB-M{i},{{d}}T10:00:0{i},OK,"));

        foreach (var i in Enumerable.Range(1, 4))
            await ArchivedFile(Processed, $"inbox-multi-{i}.csv");

        Assert.Equal(4, (await Results("2026-09-05")).Length);
        Assert.Empty(Directory.GetFiles(Failed));
    }

    [Fact]
    public async Task 影像檔依檔名接到對應的NG面板_排進AI初判()
    {
        Drop("inbox-img.csv", Csv("2026-09-06", "AOI-01,P-INB-IMG,{d}T10:00:00,NG,Scratch"));
        Drop("P-INB-IMG#1.png", Png("inbox-img-1"));

        await ArchivedFile(Processed, "inbox-img.csv");
        await ArchivedFile(Processed, "P-INB-IMG#1.png");
        var resultId = Assert.Single(await Results("2026-09-06")).GetProperty("id").GetInt64();
        var image = Assert.Single((await Qa.GetFromJsonAsync<JsonElement>($"/api/results/{resultId}/images")).EnumerateArray());
        var done = await AiWait.UntilDoneAsync(client: Qa, resultId: resultId, imageId: image.GetProperty("id").GetInt64());

        Assert.Equal(InboxProcessor.Uploader, image.GetProperty("uploadedBy").GetString());
        Assert.Equal("Succeeded", done.GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public async Task 整份失敗的檔案_修好設定後丟回收件夾_要能匯入()
    {
        // 新機台 AOI-04 還沒建進系統，整份都是「未知的機台」→ failed
        var csv = Csv("2026-09-07", "AOI-04,P-INB-NEW-1,{d}T10:00:00,OK,", "AOI-04,P-INB-NEW-2,{d}T10:00:01,NG,Mura");
        Drop("inbox-new-machine.csv", csv);
        await ArchivedFile(Failed, "inbox-new-machine.csv");

        await AddMachine(code: "AOI-04");
        Drop("inbox-new-machine.csv", csv);
        var archived = await ArchivedFile(Processed, "inbox-new-machine.csv");

        Assert.Contains("成功 2", await File.ReadAllTextAsync(archived + InboxFiles.ReportSuffix));
        Assert.Equal(2, (await Results("2026-09-07")).Length);
    }

    [Fact]
    public async Task 部分列失敗的檔案再丟一次_重新匯入_已匯入的列略過()
    {
        var csv = Csv("2026-09-08", "AOI-01,P-INB-PART-1,{d}T10:00:00,OK,", "AOI-99,P-INB-PART-2,{d}T10:00:01,OK,");
        Drop("inbox-partial.csv", csv);
        await ArchivedFile(Processed, "inbox-partial.csv");

        Drop("inbox-partial.csv", csv);
        var second = await WaitUntil(() => Archived(Processed, "inbox-partial.csv").ElementAtOrDefault(1), "第二份搬進 processed");
        var report = await File.ReadAllTextAsync(second + InboxFiles.ReportSuffix);

        // 有錯誤列的檔案不記雜湊，所以會真的再匯入一次（而不是「先前已自動匯入」），成功的那列被當成重複
        Assert.Contains("成功 0、重複略過 1、錯誤 1", report);
        Assert.Equal(2, (await BatchesNamed("inbox-partial.csv")).Length);
    }

    [Fact]
    public async Task 收不了的影像格式與不合規則的檔名_搬到failed並說明()
    {
        Drop("P-INB-BMP.bmp", Png("inbox-bmp"));
        Drop("面板一.png", Png("inbox-badname"));

        Assert.Contains("PNG 或 JPEG", await File.ReadAllTextAsync(await ArchivedFile(Failed, "P-INB-BMP.bmp") + InboxFiles.ReportSuffix));
        Assert.Contains("面板序號", await File.ReadAllTextAsync(await ArchivedFile(Failed, "面板一.png") + InboxFiles.ReportSuffix));
    }

    [Fact]
    public async Task 影像對應的面板是AOI判OK_不用等_馬上搬到failed()
    {
        Drop("inbox-ok.csv", Csv("2026-09-09", "AOI-01,P-INB-OKPANEL,{d}T10:00:00,OK,"));
        await ArchivedFile(Processed, "inbox-ok.csv");
        var dropped = DateTime.UtcNow;
        Drop("P-INB-OKPANEL.png", Png("inbox-okpanel"));

        var archived = await ArchivedFile(Failed, "P-INB-OKPANEL.png");

        Assert.Contains("AOI 判 OK", await File.ReadAllTextAsync(archived + InboxFiles.ReportSuffix));
        // 等待時限是 2 秒（ImageWaitFor）；判 OK 的不必等到時限
        Assert.True(DateTime.UtcNow - dropped < TimeSpan.FromSeconds(2));
    }

    // 機台清單是 migration 的種子資料，沒有新增機台的 API：測試直接寫進資料庫，模擬「部署了新機台」
    private async Task AddMachine(string code)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AoiDbContext>();
        if (await db.Machines.AnyAsync(m => m.Code == code)) return;
        // 種子資料用了明確的 Id，Oracle 的 identity 不會跟著前進，所以這裡也給明確的 Id；SQL Server 要先打開 IDENTITY_INSERT
        var sql = db.Database.IsSqlServer()
            ? "SET IDENTITY_INSERT [MACHINES] ON; INSERT INTO [MACHINES] ([Id], [Code], [Line]) VALUES (104, {0}, 'L3'); SET IDENTITY_INSERT [MACHINES] OFF;"
            : "INSERT INTO \"MACHINES\" (\"Id\", \"Code\", \"Line\") VALUES (104, {0}, 'L3')";
        await db.Database.ExecuteSqlRawAsync(sql, code);
    }

    [Fact]
    public async Task 找不到面板的影像_等超過時限搬到failed()
    {
        Drop("P-INB-NOBODY.png", Png("inbox-nobody"));

        var archived = await ArchivedFile(Failed, "P-INB-NOBODY.png");

        Assert.Contains("找不到序號 P-INB-NOBODY", await File.ReadAllTextAsync(archived + InboxFiles.ReportSuffix));
    }
}
