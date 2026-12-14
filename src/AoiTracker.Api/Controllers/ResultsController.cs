using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/results")]
public class ResultsController(AoiDbContext db, TimeProvider clock) : ControllerBase
{
    private const int MaxPageSize = 200;

    public sealed record ResultDto(
        long Id, string MachineCode, string PanelSerial, DateTime InspectedAtUtc,
        AoiVerdict AoiVerdict, DefectType? DefectType, ReviewStatus ReviewStatus,
        string? ReviewedBy, DateTime? ReviewedAtUtc, string? ReviewNote);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

    public sealed record ResultQuery(
        DateOnly From, DateOnly To, string? Machine = null, AoiVerdict? Verdict = null,
        DefectType? DefectType = null, ReviewStatus? ReviewStatus = null, int Page = 1, int PageSize = 50);

    public sealed record ReviewRequest(ReviewStatus Status, string ReviewedBy, string? Note);

    /// <summary>查詢檢測結果。from、to 是台灣日期，含頭含尾。</summary>
    [HttpGet]
    public async Task<PagedResult<ResultDto>> Query([FromQuery] ResultQuery q, CancellationToken ct)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: q.From, to: q.To);
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, MaxPageSize);

        var query = db.Results.Where(r => r.InspectedAtUtc >= start && r.InspectedAtUtc < end);
        if (!string.IsNullOrWhiteSpace(q.Machine)) query = query.Where(r => r.Machine!.Code == q.Machine);
        if (q.Verdict is { } verdict) query = query.Where(r => r.AoiVerdict == verdict);
        if (q.DefectType is { } defect) query = query.Where(r => r.DefectType == defect);
        if (q.ReviewStatus is { } status) query = query.Where(r => r.ReviewStatus == status);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(r => r.InspectedAtUtc)
            .ThenBy(r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new ResultDto(
                r.Id, r.Machine!.Code, r.PanelSerial, r.InspectedAtUtc, r.AoiVerdict, r.DefectType,
                r.ReviewStatus, r.ReviewedBy, r.ReviewedAtUtc, r.ReviewNote))
            .ToListAsync(ct);

        return new PagedResult<ResultDto>(items, total, page, pageSize);
    }

    /// <summary>複判一片待複判的 NG 面板。</summary>
    [HttpPatch("{id:long}/review")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Review(long id, ReviewRequest request, CancellationToken ct)
    {
        var result = await db.Results.FindAsync([id], ct);
        if (result is null) return NotFound();

        var decision = ReviewDecision.Create(request.Status, request.ReviewedBy, clock.GetUtcNow().UtcDateTime, request.Note);
        result.ApplyReview(decision);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
