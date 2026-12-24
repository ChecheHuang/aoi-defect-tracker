using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Images;

/// <summary>
/// AI 初判的佇列。佇列就是 DEFECT_IMAGES 這張表：排隊中（Queued）的列，加上處理中卡太久（上一個 worker 中斷）的列。
/// 狀態存在資料庫，程序重啟後接著做；取走一張時用併發權杖搶，兩個 worker 同時動手只有一個搶得到。
/// </summary>
public sealed class AiAssessmentQueue(
    AoiDbContext db, IImageStore store, GeminiImageAssessor assessor, TimeProvider clock, ILogger<AiAssessmentQueue> logger)
{
    /// <summary>取下一張來初判。佇列是空的回 false。</summary>
    /// <param name="ct">程序要結束時取消：這張會停在處理中，重啟後超過 <see cref="DefectImage.StaleAfter"/> 再接手。</param>
    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var staleBefore = now - DefectImage.StaleAfter;
        // 先進先出；卡住的那張開始時間比較早，會排在前面先被接手
        var image = await db.DefectImages
            // 處理中卻沒有開始時間的（加這個欄位之前就停在處理中的舊資料）也算卡住，跟 Domain 的判斷一致
            .Where(i => i.AiStatus == AiAssessmentStatus.Queued
                        || (i.AiStatus == AiAssessmentStatus.Processing && (i.AiRequestedAtUtc == null || i.AiRequestedAtUtc <= staleBefore)))
            .OrderBy(i => i.AiRequestedAtUtc)
            .ThenBy(i => i.Id)
            .FirstOrDefaultAsync(ct);
        if (image is null) return false;

        var shouldAssess = image.BeginProcessing(now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 讀出來之後被別人先動了（另一個 worker 取走，或有人重新排隊）：這張不歸我，換下一張
            db.ChangeTracker.Clear();
            return true;
        }

        // 接手次數用完、已經記成失敗：不再呼叫模型
        if (shouldAssess) await AssessAsync(image: image, ct: ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task AssessAsync(DefectImage image, CancellationToken ct)
    {
        if (!assessor.IsConfigured)
        {
            // 排隊時有金鑰、之後拿掉再重啟的情況
            image.RecordNotConfigured();
        }
        else
        {
            try
            {
                var content = await store.ReadAsync(image.StorageKey, ct);
                var suggestion = await assessor.AssessAsync(image: content, contentType: image.ContentType, ct: ct);
                image.RecordSuggestion(suggestion: suggestion, model: assessor.Model, assessedAtUtc: clock.GetUtcNow().UtcDateTime);
            }
            // 程序要結束造成的取消不算失敗：往外丟、留在處理中，重啟後接手
            catch (Exception e) when (!ct.IsCancellationRequested && IsAssessmentFailure(e))
            {
                // 失敗記在影像上，由人決定要不要重新初判。畫面只顯示概括的原因，細節（可能含服務端的專案資訊）只留在 log
                logger.Log(IsFileProblem(e) ? LogLevel.Error : LogLevel.Warning, e, "影像 {ImageId} 的 AI 初判失敗", image.Id);
                image.RecordFailure(error: Describe(e), assessedAtUtc: clock.GetUtcNow().UtcDateTime);
            }
        }

        try
        {
            // 條件是 AiStatus 與 AiRequestedAtUtc 還是取走時的值（併發權杖）
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 這次等太久，已經被別人當成中斷而接手（或重新排隊）了：以對方那次為準，這次的結果丟掉
            logger.LogWarning("影像 {ImageId} 的初判已被另一次接手，這次的結果不寫入", image.Id);
        }
        // 其他資料庫錯誤往外丟給 worker 記 log；這張停在處理中，超過 DefectImage.StaleAfter 後 worker 會再接手
    }

    // 檔案層級的問題要有人處理（volume 被清掉、權限錯），記成錯誤；模型的問題通常過一下就好
    private static bool IsFileProblem(Exception e) => e is IOException or UnauthorizedAccessException;

    // 檔案讀不到（不見了、沒權限、I/O 錯誤）也記成失敗：留在處理中只會每 60 秒被接手、再失敗一次
    private static bool IsAssessmentFailure(Exception e) =>
        e is HttpRequestException or TaskCanceledException or AiResponseException or IOException or UnauthorizedAccessException;

    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => $"呼叫視覺模型逾時（{GeminiImageAssessor.Timeout.TotalSeconds:0} 秒），請稍後重新初判",
        AiResponseException => "視覺模型的回應格式不正確，請稍後重新初判",
        HttpRequestException { StatusCode: { } status } => $"視覺模型服務回應 HTTP {(int)status}，請稍後重新初判",
        FileNotFoundException or DirectoryNotFoundException => "影像檔不存在，請聯絡系統管理員",
        IOException or UnauthorizedAccessException => "讀不到影像檔，請聯絡系統管理員",
        _ => "連不上視覺模型服務，請稍後重新初判",
    };
}
