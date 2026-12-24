using System.Security.Cryptography;
using System.Text;
using AoiTracker.Api.Controllers;
using AoiTracker.Api.Images;
using AoiTracker.Api.Imports;
using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Inbox;

/// <summary>處理一個檔案的結果：搬去哪裡、報告寫什麼；Retry 表示先留在收件夾，下一輪再試。</summary>
public sealed record InboxOutcome(InboxDisposition Disposition, string Report);

public enum InboxDisposition
{
    Processed,
    Failed,
    Retry,
}

/// <summary>
/// 處理收件夾裡一個寫完的檔案：CSV 走跟網頁上傳同一套匯入（驗證、去重、告警），影像走跟網頁上傳同一套流程（排進 AI 初判）。
/// 每個檔案一個 scope，由 <see cref="InboxWorker"/> 決定搬去 processed 或 failed。
/// </summary>
public sealed class InboxProcessor(AoiDbContext db, CsvImporter importer, DefectImageService images, ILogger<InboxProcessor> logger)
{
    /// <summary>自動匯入的影像，上傳者記成這個帳號名稱（不是真的使用者，登入不了）。</summary>
    public const string Uploader = "auto-import";

    public async Task<InboxOutcome> ProcessCsvAsync(string path, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        if (new FileInfo(path).Length == 0) return Reject(name: name, reason: "檔案是空的（0 byte）");
        if (new FileInfo(path).Length > BatchesController.MaxFileBytes)
            return Fail(name: name, reason: $"檔案超過 {BatchesController.MaxFileBytes / 1024 / 1024} MB，請分成幾個檔案");

        var bytes = await File.ReadAllBytesAsync(path, ct);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        // 程序在「寫進資料庫」與「搬走檔案」之間中斷過：資料已經在了，這次只要把檔案搬走
        var previous = await db.Batches.Where(b => b.SourceFileSha256 == sha256).Select(b => (int?)b.Id).FirstOrDefaultAsync(ct);
        if (previous is { } batchId)
            return new InboxOutcome(InboxDisposition.Processed, $"{name}\n這份檔案先前已自動匯入（匯入紀錄 #{batchId}），這次不再匯入。\n");

        ImportResult result;
        try
        {
            result = await importer.ImportAsync(fileName: name, content: Encoding.UTF8.GetString(bytes), origin: ImportOrigin.Inbox(sha256), ct: ct);
        }
        catch (ImportConflictException)
        {
            // 跟網頁上傳的內容重疊、同時寫入：下一輪再匯入一次，已存在的列會被略過
            logger.LogInformation("收件夾的 {File} 與其他匯入同時寫入，下一輪重試", name);
            return new InboxOutcome(InboxDisposition.Retry, "");
        }

        // 一列都用不了（標題錯、每一列都錯）才算失敗；部分錯誤照常匯入，錯誤寫在報告裡
        var disposition = result.Accepted == 0 && result.Duplicates == 0 && result.Errors.Count > 0
            ? InboxDisposition.Failed
            : InboxDisposition.Processed;
        return new InboxOutcome(disposition, ImportReport(result));
    }

    /// <param name="firstSeenUtc">第一次在收件夾看到這個檔案的時間：影像比 CSV 早到時，等到 <paramref name="waitForPanel"/> 為止。</param>
    public async Task<InboxOutcome> ProcessImageAsync(string path, DateTime firstSeenUtc, DateTime nowUtc, TimeSpan waitForPanel, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        var serial = InboxFiles.PanelSerialOf(name) ?? throw new ArgumentException($"不是影像檔名：{name}", nameof(path));
        if (new FileInfo(path).Length == 0) return Reject(name: name, reason: "檔案是空的（0 byte）");
        if (new FileInfo(path).Length > ImageFile.MaxBytes)
            return Fail(name: name, reason: $"影像檔不可超過 {ImageFile.MaxBytes / 1024 / 1024} MB");

        // 同一個序號可能重新檢測過好幾次，接在最近一次判 NG 的那筆
        var result = await db.Results
            .Where(r => r.PanelSerial == serial && r.AoiVerdict == AoiVerdict.Ng)
            .OrderByDescending(r => r.InspectedAtUtc)
            .FirstOrDefaultAsync(ct);
        // 面板在、但每次都判 OK：等再久也接不上，馬上搬到 failed
        if (result is null && await db.Results.AnyAsync(r => r.PanelSerial == serial, ct))
            return Fail(name: name, reason: $"序號 {serial} 的檢測結果都是 AOI 判 OK，只有 NG 的面板需要瑕疵影像");
        if (result is null)
            return nowUtc - firstSeenUtc < waitForPanel
                ? new InboxOutcome(InboxDisposition.Retry, "")
                : Fail(name: name, reason: $"等了 {waitForPanel.TotalMinutes:0} 分鐘，仍找不到序號 {serial} 的檢測結果（CSV 還沒匯入？）");

        try
        {
            var image = await images.UploadAsync(result: result, content: await File.ReadAllBytesAsync(path, ct), uploadedBy: Uploader, ct: ct);
            return new InboxOutcome(InboxDisposition.Processed, $"{name}\n已接到面板 {serial}（檢測結果 #{result.Id}），影像 #{image.Id}，AI 初判：{image.AiStatus}\n");
        }
        catch (DuplicateImageException)
        {
            // 程序在寫進資料庫之後、搬走檔案之前中斷過，或同一張圖丟了兩次：不算失敗
            return new InboxOutcome(InboxDisposition.Processed, $"{name}\n面板 {serial} 已經有這張影像，這次不再上傳。\n");
        }
        catch (DomainException e)
        {
            return Fail(name: name, reason: e.Message);
        }
    }

    /// <summary>不用讀內容就知道處理不了的檔案（格式不收、檔名不合規則、空檔）。</summary>
    public static InboxOutcome Reject(string name, string reason) => Fail(name: name, reason: reason);

    private static InboxOutcome Fail(string name, string reason) => new(InboxDisposition.Failed, $"{name}\n處理失敗：{reason}\n");

    private static string ImportReport(ImportResult result) =>
        new StringBuilder()
            .AppendLine(result.FileName)
            .AppendLine($"匯入紀錄 #{result.BatchId}：總列數 {result.TotalRows}、成功 {result.Accepted}、重複略過 {result.Duplicates}、錯誤 {result.Errors.Count}")
            .AppendJoin("", result.Errors.Select(e => $"第 {e.LineNumber} 行：{e.Reason}\n"))
            .ToString();
}
