using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Domain.Reports;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Reports;

public static class ReportData
{
    // 在資料庫裡 GROUP BY 後只傳回「天數 × 機台 × 判定組合」幾十列，
    // 不把每一片面板的明細拉回 API 再算，資料量變大時記憶體和傳輸量都不會跟著漲
    public static async Task<IReadOnlyList<YieldBucket>> LoadBucketsAsync(
        AoiDbContext db, DateOnly from, DateOnly to, string? machine, CancellationToken ct)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: from, to: to);
        var query = db.Results.Where(r => r.InspectedAtUtc >= start && r.InspectedAtUtc < end);
        if (!string.IsNullOrWhiteSpace(machine)) query = query.Where(r => r.Machine!.Code == machine);

        var rows = await query
            .GroupBy(r => new
            {
                // UTC 加 8 小時再取日期就是台灣日期，不然台灣凌晨 0～8 點的資料會算到前一天
                TaiwanDay = r.InspectedAtUtc.AddHours(TaiwanTime.UtcOffsetHours).Date,
                MachineCode = r.Machine!.Code,
                r.AoiVerdict,
                r.DefectType,
                r.ReviewStatus,
            })
            .Select(g => new
            {
                g.Key.TaiwanDay,
                g.Key.MachineCode,
                g.Key.AoiVerdict,
                g.Key.DefectType,
                g.Key.ReviewStatus,
                Count = g.Count(),
            })
            .ToListAsync(ct);

        return rows
            .Select(r => new YieldBucket(
                MachineCode: r.MachineCode,
                TaiwanDate: DateOnly.FromDateTime(r.TaiwanDay),
                Verdict: r.AoiVerdict,
                DefectType: r.DefectType,
                ReviewStatus: r.ReviewStatus,
                Count: r.Count))
            .ToList();
    }

    /// <summary>
    /// 範圍內已複判的 NG 面板，每張拿到 AI 建議的影像一列（同一片可能有好幾列，取哪一張由 Domain 決定）。
    /// 一致率與初判評估報表共用。
    /// </summary>
    public static async Task<IReadOnlyList<AiReviewPair>> LoadAiReviewPairsAsync(AoiDbContext db, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: from, to: to);
        var rows = await db.DefectImages
            .Where(i => i.AiStatus == AiAssessmentStatus.Succeeded)
            .Join(db.Results, i => i.ResultId, r => r.Id, (i, r) => new { Image = i, Result = r })
            .Where(x => x.Result.InspectedAtUtc >= start && x.Result.InspectedAtUtc < end
                        && (x.Result.ReviewStatus == ReviewStatus.ConfirmedDefect || x.Result.ReviewStatus == ReviewStatus.FalseCall))
            .Select(x => new
            {
                x.Result.Id,
                ImageId = x.Image.Id,
                x.Image.UploadedAtUtc,
                x.Image.AiVerdict,
                x.Image.AiDefectType,
                x.Image.AiConfidence,
                AoiDefectType = x.Result.DefectType,
                x.Result.ReviewStatus,
            })
            .ToListAsync(ct);

        // 成功的初判一定有結果與信心（Domain 的 RecordSuggestion 一起寫）
        return rows
            .Select(r => new AiReviewPair(
                ResultId: r.Id, ImageId: r.ImageId, UploadedAtUtc: r.UploadedAtUtc,
                AiVerdict: r.AiVerdict!.Value, AiDefectType: r.AiDefectType, AiConfidence: r.AiConfidence!.Value,
                AoiDefectType: r.AoiDefectType, HumanStatus: r.ReviewStatus))
            .ToList();
    }
}
