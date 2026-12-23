using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Images;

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
            await store.DeleteAsync(image.StorageKey, CancellationToken.None);
            db.ChangeTracker.Clear();
            // 兩個人同時傳同一張圖：先查時都還沒有，後寫的那個被唯一索引擋下
            if (await IsDuplicateAsync(resultId: result.Id, sha256: file.Sha256, ct: CancellationToken.None))
                throw new DomainException(DuplicateMessage);
            throw;
        }

        await AssessAsync(image: image, content: file.Content);
        return image;
    }

    /// <summary>重新請模型初判。只有還沒拿到建議的（失敗、沒設定金鑰、中斷在處理中）才可以。</summary>
    public async Task ReassessAsync(DefectImage image, CancellationToken ct)
    {
        if (!image.CanReassess) throw new DomainException("這張影像已經有 AI 建議，不再重新分析");
        var content = await store.ReadAsync(image.StorageKey, ct);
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
                // 模型失敗不該讓上傳失敗：影像已經存好了。把原因記在這張影像上，畫面顯示並可重試
                logger.LogWarning(e, "影像 {ImageId} 的 AI 初判失敗", image.Id);
                image.RecordFailure(error: Describe(e), assessedAtUtc: clock.GetUtcNow().UtcDateTime);
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => $"呼叫視覺模型逾時（{GeminiImageAssessor.Timeout.TotalSeconds:0} 秒）",
        AiResponseException => $"視覺模型的回應無法解讀：{e.Message}",
        _ => e.Message,
    };

    private Task<bool> IsDuplicateAsync(long resultId, string sha256, CancellationToken ct) =>
        db.DefectImages.AnyAsync(i => i.ResultId == resultId && i.Sha256 == sha256, ct);
}
