using AoiTracker.Domain;
using AoiTracker.Domain.Reports;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Reports;

/// <summary>報表的資料讀取：從資料庫撈出區間內的樣本，計算交給 YieldCalculator。</summary>
public static class ReportData
{
    public static async Task<IReadOnlyList<YieldSample>> LoadSamplesAsync(
        AoiDbContext db, DateOnly from, DateOnly to, string? machine, CancellationToken ct)
    {
        var (start, end) = TaiwanTime.RangeUtc(from: from, to: to);
        var query = db.Results.Where(r => r.InspectedAtUtc >= start && r.InspectedAtUtc < end);
        if (!string.IsNullOrWhiteSpace(machine)) query = query.Where(r => r.Machine!.Code == machine);

        return await query
            .Select(r => new YieldSample(r.Machine!.Code, r.InspectedAtUtc, r.AoiVerdict, r.DefectType, r.ReviewStatus))
            .ToListAsync(ct);
    }
}
