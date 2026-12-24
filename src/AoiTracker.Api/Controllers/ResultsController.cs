using AoiTracker.Api.Alerts;
using AoiTracker.Domain;
using AoiTracker.Domain.Alerts;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/results")]
public class ResultsController(AoiDbContext db, YieldAlertService alerts, TimeProvider clock) : ControllerBase
{
    private const int MaxPageSize = 200;
    // 頁碼上限：(頁碼 - 1) × 每頁筆數 不能超過 int，否則 OFFSET 會變成負數
    private const int MaxPage = int.MaxValue / MaxPageSize;

    // ReviewedBy 是帳號（不會變，用來追查）；ReviewedByName 是查詢當下的顯示名稱，帳號不在了就是 null
    public sealed record ResultDto(
        long Id, string MachineCode, string PanelSerial, DateTime InspectedAtUtc,
        AoiVerdict AoiVerdict, DefectType? DefectType, ReviewStatus ReviewStatus,
        string? ReviewedBy, string? ReviewedByName, DateTime? ReviewedAtUtc, string? ReviewNote);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

    public sealed record ResultQuery(
        DateOnly From, DateOnly To, string? Machine = null, AoiVerdict? Verdict = null,
        DefectType? DefectType = null, ReviewStatus? ReviewStatus = null, int Page = 1, int PageSize = 50);

    // 複判人員不由前端傳：一律取登入身分，才不能冒用別人的名字
    // SeenStatus：送出時畫面上顯示的複判狀態，跟資料庫現況不同就回 409
    public sealed record ReviewRequest(ReviewStatus Status, ReviewStatus SeenStatus, string? Note);

    public sealed record ReviewEventDto(ReviewStatus FromStatus, ReviewStatus ToStatus, string ReviewedBy, string? ReviewedByName, DateTime ReviewedAtUtc, string? Note);

    /// <summary>查詢檢測結果。from、to 是台灣日期，含頭含尾。</summary>
    [HttpGet]
    public async Task<PagedResult<ResultDto>> Query([FromQuery] ResultQuery q, CancellationToken ct)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: q.From, to: q.To);
        var page = Math.Clamp(q.Page, 1, MaxPage);
        var pageSize = Math.Clamp(q.PageSize, 1, MaxPageSize);

        var query = db.Results.Where(r => r.InspectedAtUtc >= start && r.InspectedAtUtc < end);
        if (!string.IsNullOrWhiteSpace(q.Machine)) query = query.Where(r => r.Machine!.Code == q.Machine);
        if (q.Verdict is { } verdict) query = query.Where(r => r.AoiVerdict == verdict);
        if (q.DefectType is { } defect) query = query.Where(r => r.DefectType == defect);
        if (q.ReviewStatus is { } status) query = query.Where(r => r.ReviewStatus == status);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(r => r.InspectedAtUtc)
            // 同一秒的兩片用 Id 決定先後，分頁才穩定。方向要跟檢測時間一樣是遞減：
            // 索引裡是（時間, Id）由小到大，整個倒著讀剛好就是這個順序，資料庫讀到第 N 頁就能停，不必先把整段範圍排序
            .ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new ResultDto(
                r.Id, r.Machine!.Code, r.PanelSerial, r.InspectedAtUtc, r.AoiVerdict, r.DefectType,
                r.ReviewStatus, r.ReviewedBy,
                db.Users.Where(u => u.Username == r.ReviewedBy).Select(u => u.DisplayName).FirstOrDefault(),
                r.ReviewedAtUtc, r.ReviewNote))
            .ToListAsync(ct);

        return new PagedResult<ResultDto>(items, total, page, pageSize);
    }

    /// <summary>複判一片 NG 面板。已複判過的可以改判，但必須填理由；每一次都會留下一筆歷史。</summary>
    [HttpPatch("{id:long}/review")]
    [Authorize(Roles = nameof(UserRole.Qa))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Review(long id, ReviewRequest request, CancellationToken ct)
    {
        var result = await db.Results.FindAsync([id], ct);
        if (result is null) return NotFound();

        var decision = ReviewDecision.Create(request.Status, request.SeenStatus, User.Identity!.Name!, clock.GetUtcNow().UtcDateTime, request.Note);
        // 狀態更新與歷史新增在同一次 SaveChanges，也就是同一個交易：不會只成功一半
        db.ReviewEvents.Add(result.ApplyReview(decision));
        await db.SaveChangesAsync(ct);

        // 複判會改變誤判率：已經存好才評估「誤判率突然升高」，評估失敗不影響複判
        var machineCode = await db.Machines.Where(m => m.Id == result.MachineId).Select(m => m.Code).SingleAsync(ct);
        await alerts.EvaluateAfterChangeAsync(
            targets: [YieldAlertRules.DayOf(machineCode: machineCode, inspectedAtUtc: result.InspectedAtUtc)], ct: ct);
        return NoContent();
    }

    /// <summary>一片面板的複判歷史，由舊到新。</summary>
    [HttpGet("{id:long}/reviews")]
    [ProducesResponseType<IReadOnlyList<ReviewEventDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ReviewEventDto>>> Reviews(long id, CancellationToken ct)
    {
        if (!await db.Results.AnyAsync(r => r.Id == id, ct)) return NotFound();

        return await db.ReviewEvents
            .Where(v => v.ResultId == id)
            .OrderBy(v => v.ReviewedAtUtc)
            .ThenBy(v => v.Id)
            .Select(v => new ReviewEventDto(
                v.FromStatus, v.ToStatus, v.ReviewedBy,
                db.Users.Where(u => u.Username == v.ReviewedBy).Select(u => u.DisplayName).FirstOrDefault(),
                v.ReviewedAtUtc, v.Note))
            .ToListAsync(ct);
    }
}
