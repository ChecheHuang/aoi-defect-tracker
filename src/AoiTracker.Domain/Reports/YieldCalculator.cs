namespace AoiTracker.Domain.Reports;

// 資料庫依（台灣日期、機台、判定、缺陷、複判狀態）GROUP BY 後的一列：Count 片面板有相同的這組屬性
public sealed record YieldBucket(string MachineCode, DateOnly TaiwanDate, AoiVerdict Verdict, DefectType? DefectType, ReviewStatus ReviewStatus, int Count);

public sealed record YieldSummary(
    string Group,
    int Total,
    int AoiOk,
    int AoiNg,
    int Pending,
    int ConfirmedDefect,
    int FalseCall,
    double AoiYield,
    double ActualYield,
    double? FalseCallRate);

public sealed record DefectCount(DefectType DefectType, int Count);

public enum YieldGrouping
{
    Day,
    Machine,
}

// 良率定義見 docs/spec.md §3
public static class YieldCalculator
{
    public static YieldSummary Summarize(string group, IReadOnlyCollection<YieldBucket> buckets)
    {
        int CountWhere(Func<YieldBucket, bool> predicate) => buckets.Where(predicate).Sum(b => b.Count);

        var total = buckets.Sum(b => b.Count);
        var aoiOk = CountWhere(b => b.Verdict == AoiVerdict.Ok);
        var pending = CountWhere(b => b.ReviewStatus == ReviewStatus.Pending);
        var confirmed = CountWhere(b => b.ReviewStatus == ReviewStatus.ConfirmedDefect);
        var falseCall = CountWhere(b => b.ReviewStatus == ReviewStatus.FalseCall);
        var reviewed = confirmed + falseCall;

        return new YieldSummary(
            Group: group,
            Total: total,
            AoiOk: aoiOk,
            AoiNg: total - aoiOk,
            Pending: pending,
            ConfirmedDefect: confirmed,
            FalseCall: falseCall,
            AoiYield: Ratio(numerator: aoiOk, denominator: total),
            // 還沒複判的 NG 片先算不良
            ActualYield: Ratio(numerator: aoiOk + falseCall, denominator: total),
            FalseCallRate: reviewed == 0 ? null : Ratio(numerator: falseCall, denominator: reviewed));
    }

    public static IReadOnlyList<YieldSummary> GroupBy(YieldGrouping grouping, IReadOnlyCollection<YieldBucket> buckets) =>
        buckets
            .GroupBy(b => GroupKey(grouping: grouping, bucket: b))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Summarize(group: g.Key, buckets: g.ToList()))
            .ToList();

    public static IReadOnlyList<DefectCount> DefectDistribution(IReadOnlyCollection<YieldBucket> buckets) =>
        buckets
            .Where(b => b.DefectType is not null)
            .GroupBy(b => b.DefectType!.Value)
            .Select(g => new DefectCount(g.Key, g.Sum(b => b.Count)))
            .OrderByDescending(d => d.Count)
            .ThenBy(d => d.DefectType)
            .ToList();

    private static string GroupKey(YieldGrouping grouping, YieldBucket bucket) => grouping switch
    {
        YieldGrouping.Day => bucket.TaiwanDate.ToString("yyyy-MM-dd"),
        YieldGrouping.Machine => bucket.MachineCode,
        _ => throw new ArgumentOutOfRangeException(nameof(grouping)),
    };

    private static double Ratio(int numerator, int denominator) =>
        denominator == 0 ? 0 : Math.Round((double)numerator / denominator, 4);
}
