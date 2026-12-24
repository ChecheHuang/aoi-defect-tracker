using System.Text.RegularExpressions;
using AoiTracker.Domain;

namespace AoiTracker.Api.Inbox;

public enum InboxFileKind
{
    /// <summary>不處理、留在原地：暫存檔（機台寫到一半）、隱藏檔、跟匯入無關的副檔名（.txt 等）。</summary>
    Ignored,
    Csv,
    Image,
    /// <summary>看起來是要給系統的影像，但格式不收或檔名不合規則：搬到 failed 並寫原因，不要默默留在收件夾。</summary>
    Unsupported,
}

/// <summary>某個檔案在某一輪掃描時看到的樣子。</summary>
public sealed record InboxFileSnapshot(string Name, long SizeBytes, DateTime LastWriteUtc);

/// <summary>上一輪看到的樣子，加上從什麼時候開始沒再變。</summary>
public sealed record InboxObservation(long SizeBytes, DateTime LastWriteUtc, DateTime FirstSeenUtc, DateTime UnchangedSinceUtc);

/// <summary>一輪掃描的結論：哪些檔案已經寫完可以處理，以及下一輪要拿來比對的紀錄。</summary>
public sealed record InboxScan(IReadOnlyList<InboxReadyFile> Ready, IReadOnlyDictionary<string, InboxObservation> Observations);

public sealed record InboxReadyFile(string Name, InboxFileKind Kind, DateTime FirstSeenUtc);

/// <summary>收件夾的命名規則與「檔案寫完了沒」的判斷。全部是純函式，I/O 在 <see cref="InboxWorker"/>。</summary>
public static partial class InboxFiles
{
    public const string ProcessedFolder = "processed";
    public const string FailedFolder = "failed";
    public const string ReportSuffix = ".report.txt";

    // 機台先寫成這些副檔名、寫完再改名：改名是原子的，看到正式檔名就代表內容完整
    private static readonly string[] TemporarySuffixes = [".tmp", ".part", ".partial", ".filepart"];

    // 機台常見的影像格式。這些副檔名的檔案一定是要給系統的，處理不了也要搬走、說明原因
    private static readonly string[] AcceptedImageExtensions = [".png", ".jpg", ".jpeg"];
    private static readonly string[] OtherImageExtensions = [".bmp", ".tif", ".tiff", ".gif", ".webp"];

    // 影像檔名：面板序號（跟 CSV 同一條規則），後面可以接「#任何字」區分同一片的多張（P20261207-0001#2.png）。
    // 分隔符號用 # 而不是 _：序號本身可以有 _ 和 .，用 _ 的話 LOT_0001.png 會被拆成序號 LOT
    [GeneratedRegex("^(?<serial>" + PanelSerial.Pattern + @")(#[^.]*)?\.(png|jpe?g)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImageNamePattern();

    public static InboxFileKind Classify(string name)
    {
        if (name.StartsWith('.') || TemporarySuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            return InboxFileKind.Ignored;
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) return InboxFileKind.Csv;
        if (ImageNamePattern().IsMatch(name)) return InboxFileKind.Image;
        return HasExtension(name, AcceptedImageExtensions) || HasExtension(name, OtherImageExtensions)
            ? InboxFileKind.Unsupported
            : InboxFileKind.Ignored;
    }

    /// <summary>為什麼處理不了（<see cref="InboxFileKind.Unsupported"/> 的檔案）。</summary>
    public static string UnsupportedReason(string name) =>
        HasExtension(name, AcceptedImageExtensions)
            ? $"影像檔名要是面板序號，例如 P20261207-0001.png，同一片多張用 P20261207-0001#2.png（{PanelSerial.Rule}）"
            : "只收 PNG 或 JPEG 影像，BMP、TIFF 等格式要先在機台端轉檔";

    private static bool HasExtension(string name, string[] extensions) =>
        extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>影像檔名對應的面板序號（轉大寫，跟 CSV 匯入一樣）；不是影像檔名回 null。</summary>
    public static string? PanelSerialOf(string imageName)
    {
        var match = ImageNamePattern().Match(imageName);
        return match.Success ? match.Groups["serial"].Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// 比對這一輪與上一輪：大小與修改時間連續 <paramref name="stableFor"/> 沒變才算寫完。
    /// 這是給「機台直接寫正式檔名、沒有用暫存檔改名」的情況；有用暫存檔的，改名後再等一下也無妨。
    /// 程序重啟後紀錄是空的，只是重新等一次，不會漏也不會重複處理（重複由資料庫擋）。
    /// </summary>
    /// <param name="emptyFileGrace">0 byte 的檔案要等更久才處理（當成失敗）：機台可能先建檔、過一下才開始寫。</param>
    public static InboxScan Observe(
        IReadOnlyDictionary<string, InboxObservation> previous,
        IReadOnlyCollection<InboxFileSnapshot> current,
        DateTime nowUtc,
        TimeSpan stableFor,
        TimeSpan emptyFileGrace)
    {
        var observations = current
            .Where(f => Classify(f.Name) != InboxFileKind.Ignored)
            .ToDictionary(
                f => f.Name,
                f => previous.TryGetValue(f.Name, out var seen) && seen.SizeBytes == f.SizeBytes && seen.LastWriteUtc == f.LastWriteUtc
                    ? seen
                    : new InboxObservation(
                        SizeBytes: f.SizeBytes,
                        LastWriteUtc: f.LastWriteUtc,
                        FirstSeenUtc: previous.TryGetValue(f.Name, out var earlier) ? earlier.FirstSeenUtc : nowUtc,
                        UnchangedSinceUtc: nowUtc));

        // CSV 先處理：同一輪一起丟進來的影像，才找得到剛匯入的面板
        var ready = observations
            .Where(o => nowUtc - o.Value.UnchangedSinceUtc >= (o.Value.SizeBytes > 0 ? stableFor : emptyFileGrace))
            .Select(o => new InboxReadyFile(Name: o.Key, Kind: Classify(o.Key), FirstSeenUtc: o.Value.FirstSeenUtc))
            .OrderBy(f => f.Kind == InboxFileKind.Csv ? 0 : 1)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();

        return new InboxScan(Ready: ready, Observations: observations);
    }

    /// <summary>搬進 processed／failed 時的檔名：前面加上處理時間，同名的檔案再丟一次也不會蓋掉前一份。</summary>
    public static string ArchivedName(string name, DateTime processedAtUtc) => $"{processedAtUtc:yyyyMMdd'T'HHmmssfff'Z'}_{name}";
}
