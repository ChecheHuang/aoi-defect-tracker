using AoiTracker.Api.Images;
using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace AoiTracker.Api.Controllers;

[ApiController]
public class DefectImagesController(
    AoiDbContext db, DefectImageService images, IImageStore store, TimeProvider clock, ILogger<DefectImagesController> logger) : ControllerBase
{
    // 跟 CSV 上傳一樣，multipart 的分隔線與標頭會比檔案本身多一點
    private const long MultipartOverheadBytes = 64 * 1024;

    /// <summary>
    /// AI 初判。Status 不是 Succeeded 時，Verdict 等欄位都是 null；RequestedAtUtc 是這一次初判開始的時間。
    /// CanReassess 是查詢當下（伺服器時間）能不能重新初判，前端照它決定要不要顯示按鈕。
    /// </summary>
    public sealed record AiSuggestionDto(
        AiAssessmentStatus Status, ReviewStatus? Verdict, DefectType? DefectType, double? Confidence,
        string? Reason, string? Model, string? Error, DateTime? AssessedAtUtc, DateTime? RequestedAtUtc, bool CanReassess);

    public sealed record DefectImageDto(
        long Id, long ResultId, string ContentType, long SizeBytes, string Sha256,
        string UploadedBy, string? UploadedByName, DateTime UploadedAtUtc, AiSuggestionDto Ai);

    /// <summary>
    /// 替一片 NG 面板上傳瑕疵影像（PNG 或 JPEG，上限 5 MB）。存好就回應，AI 初判排進背景佇列（狀態「排隊中」），
    /// 之後重抓清單看結果。AI 只給建議，不會改複判結果。
    /// </summary>
    [HttpPost("api/results/{id:long}/images")]
    [Authorize(Roles = nameof(UserRole.Qa))]
    [RequestSizeLimit(ImageFile.MaxBytes + MultipartOverheadBytes)]
    [ProducesResponseType<DefectImageDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DefectImageDto>> Upload(long id, IFormFile file, CancellationToken ct)
    {
        var result = await db.Results.FindAsync([id], ct);
        if (result is null) return NotFound();
        // 先看宣告的長度，太大的不用整個讀進記憶體
        if (file.Length > ImageFile.MaxBytes)
            return Problem(title: $"影像檔不可超過 {ImageFile.MaxBytes / 1024 / 1024} MB", statusCode: StatusCodes.Status400BadRequest);

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var image = await images.UploadAsync(result: result, content: buffer.ToArray(), uploadedBy: User.Identity!.Name!, ct: ct);

        var dto = await Project(db.DefectImages.Where(i => i.Id == image.Id)).SingleAsync(ct);
        return CreatedAtAction(nameof(GetContent), new { id = image.Id }, dto);
    }

    /// <summary>一片面板的瑕疵影像與 AI 初判，依上傳時間由舊到新。</summary>
    [HttpGet("api/results/{id:long}/images")]
    [ProducesResponseType<IReadOnlyList<DefectImageDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<DefectImageDto>>> List(long id, CancellationToken ct)
    {
        if (!await db.Results.AnyAsync(r => r.Id == id, ct)) return NotFound();
        return await Project(db.DefectImages
                .Where(i => i.ResultId == id)
                .OrderBy(i => i.UploadedAtUtc)
                .ThenBy(i => i.Id))
            .ToListAsync(ct);
    }

    /// <summary>影像檔本身。要登入才能看，所以前端用 fetch 帶 token 取回，不能直接放在 img 的 src。</summary>
    [HttpGet("api/images/{id:long}/content")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetContent(long id, CancellationToken ct)
    {
        var image = await db.DefectImages.FindAsync([id], ct);
        if (image is null) return NotFound();

        byte[] bytes;
        try
        {
            bytes = await store.ReadAsync(image.StorageKey, ct);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // 資料庫有紀錄、檔案卻不見了：volume 被清掉或搬錯，需要有人處理，所以記成錯誤
            logger.LogError(e, "影像 {ImageId} 的檔案不存在（{StorageKey}）", image.Id, image.StorageKey);
            return Problem(title: "影像檔不存在", statusCode: StatusCodes.Status404NotFound);
        }

        // Content-Type 用上傳時依檔案簽章判斷出的值；再叫瀏覽器不要自己猜、也不要把它當網頁執行
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        // 影像上傳後不會再改，可以讓瀏覽器快取；含登入資訊，只能存在使用者自己的瀏覽器
        Response.Headers.CacheControl = "private, max-age=86400";
        return File(bytes, image.ContentType, lastModified: null, entityTag: new EntityTagHeaderValue($"\"{image.Sha256}\""));
    }

    /// <summary>
    /// 重新排進 AI 初判的佇列（上次失敗、當時沒設定金鑰、或處理中超過一分鐘），回 202 與目前狀態，結果由背景 worker 寫回。
    /// 已經有建議的回 400；還在排隊或別人正在初判的回 409；影像檔不見了回 404。
    /// </summary>
    [HttpPost("api/images/{id:long}/assessment")]
    [Authorize(Roles = nameof(UserRole.Qa))]
    [ProducesResponseType<DefectImageDto>(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<DefectImageDto>> Reassess(long id, CancellationToken ct)
    {
        var image = await db.DefectImages.FindAsync([id], ct);
        if (image is null) return NotFound();

        await images.ReassessAsync(image, ct);
        return Accepted(await Project(db.DefectImages.Where(i => i.Id == id)).SingleAsync(ct));
    }

    // 最外層的投影裡可以呼叫 C# 方法（EF Core 在用戶端算），CanReassess 就用 Domain 的同一條規則
    private IQueryable<DefectImageDto> Project(IQueryable<DefectImage> query)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return query.Select(i => new DefectImageDto(
            Id: i.Id,
            ResultId: i.ResultId,
            ContentType: i.ContentType,
            SizeBytes: i.SizeBytes,
            Sha256: i.Sha256,
            UploadedBy: i.UploadedBy,
            UploadedByName: db.Users.Where(u => u.Username == i.UploadedBy).Select(u => u.DisplayName).FirstOrDefault(),
            UploadedAtUtc: i.UploadedAtUtc,
            Ai: new AiSuggestionDto(
                Status: i.AiStatus,
                Verdict: i.AiVerdict,
                DefectType: i.AiDefectType,
                Confidence: i.AiConfidence,
                Reason: i.AiReason,
                Model: i.AiModel,
                Error: i.AiError,
                AssessedAtUtc: i.AiAssessedAtUtc,
                RequestedAtUtc: i.AiRequestedAtUtc,
                CanReassess: DefectImage.CanReassessAt(status: i.AiStatus, requestedAtUtc: i.AiRequestedAtUtc, nowUtc: now))));
    }
}
