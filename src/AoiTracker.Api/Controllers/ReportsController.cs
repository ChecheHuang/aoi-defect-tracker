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

    /// <summary>
    /// AI 初判與人的複判結果一致的比例。範圍內已複判、且至少有一張影像拿到 AI 建議的面板才算；
    /// 同一片有多張影像時，用最後上傳、且有建議的那張。比的是面板目前的複判結果（改判過就用改判後的）。
    /// </summary>
    [HttpGet("ai-agreement")]
    public async Task<AiAgreementSummary> AiAgreementRate([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct = default) =>
        AiAgreement.Summarize(await ReportData.LoadAiReviewPairsAsync(db: db, from: from, to: to, ct: ct));

    /// <summary>
    /// AI 初判評估：依 AOI 判的缺陷類型列出 AI 建議 × 人工判定的混淆矩陣與類型一致的片數，
    /// 以及信心門檻 0.5／0.7／0.9 下的涵蓋率（達門檻的片數）與一致率。面板的取法跟一致率相同。
    /// 分母少於 minSampleForRate（30）片時不給百分比（rate 是 null），只看 count／outOf。
    /// </summary>
    [HttpGet("ai-evaluation")]
    public async Task<AiEvaluationReport> AiEvaluationResult([FromQuery] DateOnly from, [FromQuery] DateOnly to, CancellationToken ct = default) =>
        AiEvaluation.Evaluate(
            pairs: await ReportData.LoadAiReviewPairsAsync(db: db, from: from, to: to, ct: ct),
            thresholds: AiEvaluation.DefaultThresholds);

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
