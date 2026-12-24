using AoiTracker.Api.Background;
using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Images;

/// <summary>資料庫有這張影像的紀錄，但檔案儲存裡找不到檔案（volume 被清掉或搬錯）。</summary>
public sealed class ImageFileMissingException(long imageId, Exception inner) : Exception($"影像 {imageId} 的檔案不存在", inner);

/// <summary>同一片面板已經有內容一模一樣的影像。是使用者輸入的問題，所以是 DomainException（回 400）。</summary>
public sealed class DuplicateImageException() : DomainException("這張影像已經上傳過了");

/// <summary>
/// 上傳瑕疵影像與重新初判的流程編排：規則在 Domain，這裡只負責檔案、資料庫的先後順序。
/// 呼叫模型交給背景 worker（<see cref="AiAssessmentQueue"/>），這裡只把影像排進佇列，請求不必等模型。
/// </summary>
public sealed class DefectImageService(
    AoiDbContext db, IImageStore store, GeminiImageAssessor assessor, AiQueueSignal queueSignal, TimeProvider clock, ILogger<DefectImageService> logger)
{
    public async Task<DefectImage> UploadAsync(InspectionResult result, byte[] content, string uploadedBy, CancellationToken ct)
    {
        var file = ImageFile.Create(content);
        if (await IsDuplicateAsync(resultId: result.Id, sha256: file.Sha256, ct: ct))
            throw new DuplicateImageException();

        var now = clock.GetUtcNow().UtcDateTime;
        var image = DefectImage.Create(
            result: result,
            file: file,
            storageKey: DefectImage.StorageKeyFor(id: Guid.NewGuid(), uploadedAtUtc: now, extension: file.Extension),
            uploadedBy: uploadedBy,
            uploadedAtUtc: now);
        if (!assessor.IsConfigured) image.RecordNotConfigured();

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
                throw new DuplicateImageException();
            throw;
        }

        // 影像與「排隊中」在同一次寫入；寫進去之後才叫醒 worker，它一定讀得到
        queueSignal.Notify();
        return image;
    }

    /// <summary>
    /// 重新排進 AI 初判的佇列：上次失敗、當時沒設定金鑰、或處理中卡太久才可以。
    /// 狀態沒被別人改過才寫得進去（併發權杖），兩個人同時按只有一個搶得到。
    /// </summary>
    /// <exception cref="AssessmentInProgressException">還在排隊，或別人正在初判。</exception>
    /// <exception cref="ImageFileMissingException">影像檔不見了。</exception>
    public async Task ReassessAsync(DefectImage image, CancellationToken ct)
    {
        // 檔案不見了就沒有排隊的意義，當下回 404 比排完隊才記成失敗好懂
        try
        {
            await store.ReadAsync(image.StorageKey, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogError(e, "影像 {ImageId} 的檔案不存在（{StorageKey}）", image.Id, image.StorageKey);
            throw new ImageFileMissingException(imageId: image.Id, inner: e);
        }

        image.BeginReassessment(clock.GetUtcNow().UtcDateTime);
        if (!assessor.IsConfigured) image.RecordNotConfigured();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 讀出來之後、寫回去之前被別人搶先（另一個人按了重試，或 worker 剛好接手卡住的那次）
            throw new AssessmentInProgressException();
        }

        if (image.AiStatus == AiAssessmentStatus.Queued) queueSignal.Notify();
    }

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
