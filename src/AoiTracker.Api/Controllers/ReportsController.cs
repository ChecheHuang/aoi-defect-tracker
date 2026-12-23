using AoiTracker.Api.Reports;
using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Domain.Reports;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/reports")]
public class ReportsController(AoiDbContext db) : ControllerBase
{
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>良率，依日（台灣日期）或依機台分組。</summary>
    [HttpGet("yield")]
    public async Task<IReadOnlyList<YieldSummary>> Yield(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] YieldGrouping groupBy = YieldGrouping.Day,
        [FromQuery] string? machine = null, CancellationToken ct = default)
    {
        var buckets = await ReportData.LoadBucketsAsync(db: db, from: from, to: to, machine: machine, ct: ct);
        return YieldCalculator.GroupBy(grouping: groupBy, buckets: buckets);
    }

    [HttpGet("defects")]
    public async Task<IReadOnlyList<DefectCount>> Defects(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] string? machine = null, CancellationToken ct = default)
    {
        var buckets = await ReportData.LoadBucketsAsync(db: db, from: from, to: to, machine: machine, ct: ct);
        return YieldCalculator.DefectDistribution(buckets);
    }

    /// <summary>
    /// AI 初判與人的複判結果一致的比例。範圍內已複判、且至少有一張影像拿到 AI 建議的面板才算；
    /// 同一片有多張影像時用最後一個建議。比的是面板目前的複判結果（改判過就用改判後的）。
    /// </summary>
    [HttpGet("ai-agreement")]
    public async Task<AiAgreementSummary> AiAgreementRate([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct = default)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: from, to: to);
        var rows = await db.DefectImages
            .Where(i => i.AiStatus == AiAssessmentStatus.Succeeded)
            .Join(db.Results, i => i.ResultId, r => r.Id, (i, r) => new { Image = i, Result = r })
            .Where(x => x.Result.InspectedAtUtc >= start && x.Result.InspectedAtUtc < end
                        && (x.Result.ReviewStatus == ReviewStatus.ConfirmedDefect || x.Result.ReviewStatus == ReviewStatus.FalseCall))
            .Select(x => new { x.Result.Id, ImageId = x.Image.Id, x.Image.AiAssessedAtUtc, x.Image.AiVerdict, x.Result.ReviewStatus })
            .ToListAsync(ct);

        return AiAgreement.Summarize(rows
            .Select(r => new AiReviewPair(
                ResultId: r.Id, ImageId: r.ImageId, SuggestedAtUtc: r.AiAssessedAtUtc!.Value,
                AiVerdict: r.AiVerdict!.Value, HumanStatus: r.ReviewStatus))
            .ToList());
    }

    [HttpGet("yield.xlsx")]
    public async Task<IActionResult> ExportExcel([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct = default)
    {
        var buckets = await ReportData.LoadBucketsAsync(db: db, from: from, to: to, machine: null, ct: ct);
        var bytes = YieldWorkbook.Build(
            from: from,
            to: to,
            byDay: YieldCalculator.GroupBy(grouping: YieldGrouping.Day, buckets: buckets),
            byMachine: YieldCalculator.GroupBy(grouping: YieldGrouping.Machine, buckets: buckets),
            defects: YieldCalculator.DefectDistribution(buckets));
        return File(bytes, XlsxContentType, $"aoi-yield-{from:yyyyMMdd}-{to:yyyyMMdd}.xlsx");
    }
}
