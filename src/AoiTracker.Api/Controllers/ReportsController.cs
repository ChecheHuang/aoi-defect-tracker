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

    /// <summary>良率統計（F5），可依日（台灣日期）或依機台分組。</summary>
    [HttpGet("yield")]
    public async Task<IReadOnlyList<YieldSummary>> Yield(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] YieldGrouping groupBy = YieldGrouping.Day,
        [FromQuery] string? machine = null, CancellationToken ct = default)
    {
        var samples = await ReportData.LoadSamplesAsync(db: db, from: from, to: to, machine: machine, ct: ct);
        return YieldCalculator.GroupBy(grouping: groupBy, samples: samples);
    }

    /// <summary>缺陷分佈（F6）。</summary>
    [HttpGet("defects")]
    public async Task<IReadOnlyList<DefectCount>> Defects(
        [FromQuery] DateOnly from, [FromQuery] DateOnly to, [FromQuery] string? machine = null, CancellationToken ct = default)
    {
        var samples = await ReportData.LoadSamplesAsync(db: db, from: from, to: to, machine: machine, ct: ct);
        return YieldCalculator.DefectDistribution(samples);
    }

    /// <summary>匯出 Excel（F7）：依日良率、依機台良率、缺陷分佈三個工作表。</summary>
    [HttpGet("yield.xlsx")]
    public async Task<IActionResult> ExportExcel([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct = default)
    {
        var samples = await ReportData.LoadSamplesAsync(db: db, from: from, to: to, machine: null, ct: ct);
        var bytes = YieldWorkbook.Build(
            from: from,
            to: to,
            byDay: YieldCalculator.GroupBy(grouping: YieldGrouping.Day, samples: samples),
            byMachine: YieldCalculator.GroupBy(grouping: YieldGrouping.Machine, samples: samples),
            defects: YieldCalculator.DefectDistribution(samples));
        return File(bytes, XlsxContentType, $"aoi-yield-{from:yyyyMMdd}-{to:yyyyMMdd}.xlsx");
    }
}
