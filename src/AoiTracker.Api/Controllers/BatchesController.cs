using System.Text;
using AoiTracker.Api.Imports;
using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/batches")]
public class BatchesController(AoiDbContext db, CsvImporter importer) : ControllerBase
{
    // 一天一台約 500 列 × 60 bytes，5 MB 夠匯入好幾天。自動匯入用同一個上限
    public const long MaxFileBytes = 5 * 1024 * 1024;
    // 整個請求比檔案本身多出 multipart 的分隔線與標頭。請求上限放寬一點，
    // 剛好 5 MB 的檔案才進得來，超過的也才輪得到下面的檢查回中文訊息
    private const long MultipartOverheadBytes = 64 * 1024;

    public sealed record BatchDto(int Id, string FileName, DateTime ImportedAtUtc, int TotalRows, int AcceptedRows, BatchSource Source);

    /// <summary>上傳 AOI 檢測結果 CSV。錯誤列略過並回報，其餘照常匯入。</summary>
    [HttpPost]
    [Authorize(Roles = nameof(UserRole.Qa))]
    [RequestSizeLimit(MaxFileBytes + MultipartOverheadBytes)]
    [ProducesResponseType<ImportResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ImportResult>> Import(IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0)
            return Problem(title: "檔案是空的", statusCode: StatusCodes.Status400BadRequest);
        if (file.Length > MaxFileBytes)
            return Problem(title: $"檔案不可超過 {MaxFileBytes / 1024 / 1024} MB", statusCode: StatusCodes.Status400BadRequest);
        if (!file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            return Problem(title: "只接受 .csv 檔", statusCode: StatusCodes.Status400BadRequest);

        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
        var content = await reader.ReadToEndAsync(ct);
        return await importer.ImportAsync(fileName: file.FileName, content: content, origin: ImportOrigin.Upload, ct: ct);
    }

    /// <summary>匯入紀錄，最新的在前。</summary>
    [HttpGet]
    public async Task<IReadOnlyList<BatchDto>> List(CancellationToken ct) =>
        await db.Batches
            .OrderByDescending(b => b.ImportedAtUtc)
            .Take(100)
            .Select(b => new BatchDto(b.Id, b.FileName, b.ImportedAtUtc, b.TotalRows, b.AcceptedRows, b.Source))
            .ToListAsync(ct);
}
