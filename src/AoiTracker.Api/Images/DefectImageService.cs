using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Images;

/// <summary>資料庫有這張影像的紀錄，但檔案儲存裡找不到檔案（volume 被清掉或搬錯）。</summary>
public sealed class ImageFileMissingException(long imageId, Exception inner) : Exception($"影像 {imageId} 的檔案不存在", inner);

/// <summary>上傳瑕疵影像與 AI 初判的流程編排：規則在 Domain，這裡只負責檔案、資料庫與呼叫模型的先後順序。</summary>
public sealed class DefectImageService(
    AoiDbContext db, IImageStore store, GeminiImageAssessor assessor, TimeProvider clock, ILogger<DefectImageService> logger)
{
    private const string DuplicateMessage = "這張影像已經上傳過了";

    public async Task<DefectImage> UploadAsync(InspectionResult result, byte[] content, string uploadedBy, CancellationToken ct)
    {
        var file = ImageFile.Create(content);
        if (await IsDuplicateAsync(resultId: result.Id, sha256: file.Sha256, ct: ct))
            throw new DomainException(DuplicateMessage);

        var now = clock.GetUtcNow().UtcDateTime;
        var image = DefectImage.Create(
            result: result,
            file: file,
            storageKey: DefectImage.StorageKeyFor(id: Guid.NewGuid(), uploadedAtUtc: now, extension: file.Extension),
            uploadedBy: uploadedBy,
            uploadedAtUtc: now);

        // 先寫檔、再寫資料庫：反過來的話，資料庫有紀錄、檔案卻沒寫成功，畫面上就會有一張打不開的圖。
        // 資料庫寫入失敗時把檔案刪掉；程序剛好在兩步之間中斷，留下的是沒人引用的檔案，不影響功能
        await store.SaveAsync(image.StorageKey, file.Content, ct);
        try
        {
            db.DefectImages.Add(image);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception)
        {
            await DeleteOrphanAsync(image.StorageKey);
            db.ChangeTracker.Clear();
            // 兩個人同時傳同一張圖：先查時都還沒有，後寫的那個被唯一索引擋下
            if (await IsDuplicateAsync(resultId: result.Id, sha256: file.Sha256, ct: CancellationToken.None))
                throw new DomainException(DuplicateMessage);
            throw;
        }

        // 建立時就是「這次上傳正在初判」，不用再搶
        await AssessAsync(image: image, content: file.Content);
        return image;
    }

    /// <summary>
    /// 重新請模型初判：上次失敗、當時沒設定金鑰、或處理中卡太久才可以。
    /// 開始前先把狀態搶成「處理中」寫進資料庫（條件是狀態沒被別人改過），兩個人同時按只有一個搶得到。
    /// </summary>
    /// <exception cref="AssessmentInProgressException">別人正在初判。</exception>
    /// <exception cref="ImageFileMissingException">影像檔不見了。</exception>
    public async Task ReassessAsync(DefectImage image, CancellationToken ct)
    {
        byte[] content;
        try
        {
            content = await store.ReadAsync(image.StorageKey, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogError(e, "影像 {ImageId} 的檔案不存在（{StorageKey}）", image.Id, image.StorageKey);
            throw new ImageFileMissingException(imageId: image.Id, inner: e);
        }

        image.BeginReassessment(clock.GetUtcNow().UtcDateTime);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 讀出來之後、寫回去之前被別人搶先開始了
            throw new AssessmentInProgressException();
        }

        await AssessAsync(image: image, content: content);
    }

    // 不跟著請求的 CancellationToken 取消：使用者關掉頁面時，模型的結果仍要記下來，
    // 不然會一直卡在「處理中」。等待上限由 HttpClient 的逾時控制
    private async Task AssessAsync(DefectImage image, ReadOnlyMemory<byte> content)
    {
        if (!assessor.IsConfigured)
        {
            image.RecordNotConfigured();
        }
        else
        {
            try
            {
                var suggestion = await assessor.AssessAsync(image: content, contentType: image.ContentType, ct: CancellationToken.None);
                image.RecordSuggestion(suggestion: suggestion, model: assessor.Model, assessedAtUtc: clock.GetUtcNow().UtcDateTime);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or AiResponseException)
            {
                // 模型失敗不該讓上傳失敗：影像已經存好了。畫面只顯示概括的原因，細節（可能含服務端的專案資訊）只留在 log
                logger.LogWarning(e, "影像 {ImageId} 的 AI 初判失敗", image.Id);
                image.RecordFailure(error: Describe(e), assessedAtUtc: clock.GetUtcNow().UtcDateTime);
            }
        }

        try
        {
            // 條件是 AiStatus 與 AiRequestedAtUtc 還是這一次開始時的值（併發權杖）
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 這次等太久，已經被別人當成中斷而重新開始了：以對方那次為準，這次的結果丟掉
            logger.LogWarning("影像 {ImageId} 的初判已被另一次重新開始，這次的結果不寫入", image.Id);
            await db.Entry(image).ReloadAsync(CancellationToken.None);
        }
        // 其他資料庫錯誤照常往外丟（回 500）。影像與紀錄已經存好、狀態停在處理中，超過 DefectImage.StaleAfter 後可以重新初判
    }

    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => $"呼叫視覺模型逾時（{GeminiImageAssessor.Timeout.TotalSeconds:0} 秒），請稍後重新初判",
        AiResponseException => "視覺模型的回應格式不正確，請稍後重新初判",
        HttpRequestException { StatusCode: { } status } => $"視覺模型服務回應 HTTP {(int)status}，請稍後重新初判",
        _ => "連不上視覺模型服務，請稍後重新初判",
    };

    // 清掉沒寫進資料庫的檔案。刪不掉只記 log：不能蓋掉原本的錯誤，也不能跳過後面的重複判斷
    private async Task DeleteOrphanAsync(string storageKey)
    {
        try
        {
            await store.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "刪不掉沒寫進資料庫的影像檔 {StorageKey}，留下一個沒人引用的檔案", storageKey);
        }
    }

    private Task<bool> IsDuplicateAsync(long resultId, string sha256, CancellationToken ct) =>
        db.DefectImages.AnyAsync(i => i.ResultId == resultId && i.Sha256 == sha256, ct);
}
