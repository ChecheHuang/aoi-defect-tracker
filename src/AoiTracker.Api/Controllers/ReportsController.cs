using AoiTracker.Api.Reports;
using AoiTracker.Domain.Reports;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc;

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
