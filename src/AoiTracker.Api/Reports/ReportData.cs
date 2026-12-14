using AoiTracker.Domain;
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
}
