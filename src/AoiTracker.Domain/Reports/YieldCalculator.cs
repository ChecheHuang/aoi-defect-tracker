namespace AoiTracker.Domain.Reports;

/// <summary>計算良率所需的最小資料；讓計算不依賴 EF 實體。</summary>
public sealed record YieldSample(string MachineCode, DateTime InspectedAtUtc, AoiVerdict Verdict, DefectType? DefectType, ReviewStatus ReviewStatus);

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

/// <summary>良率與缺陷分佈計算。純函式，定義見 docs/spec.md §3。</summary>
public static class YieldCalculator
{
    public static YieldSummary Summarize(string group, IReadOnlyCollection<YieldSample> samples)
    {
        var total = samples.Count;
        var aoiOk = samples.Count(s => s.Verdict == AoiVerdict.Ok);
        var pending = samples.Count(s => s.ReviewStatus == ReviewStatus.Pending);
        var confirmed = samples.Count(s => s.ReviewStatus == ReviewStatus.ConfirmedDefect);
        var falseCall = samples.Count(s => s.ReviewStatus == ReviewStatus.FalseCall);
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
            // 尚未複判的 NG 片暫時視為不良，所以實際良率只會隨複判往上修正。
            ActualYield: Ratio(numerator: aoiOk + falseCall, denominator: total),
            FalseCallRate: reviewed == 0 ? null : Ratio(numerator: falseCall, denominator: reviewed));
    }

    public static IReadOnlyList<YieldSummary> GroupBy(YieldGrouping grouping, IReadOnlyCollection<YieldSample> samples) =>
        samples
            .GroupBy(s => GroupKey(grouping: grouping, sample: s))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => Summarize(group: g.Key, samples: g.ToList()))
            .ToList();

    public static IReadOnlyList<DefectCount> DefectDistribution(IReadOnlyCollection<YieldSample> samples) =>
        samples
            .Where(s => s.DefectType is not null)
            .GroupBy(s => s.DefectType!.Value)
            .Select(g => new DefectCount(g.Key, g.Count()))
            .OrderByDescending(d => d.Count)
            .ThenBy(d => d.DefectType)
            .ToList();

    private static string GroupKey(YieldGrouping grouping, YieldSample sample) => grouping switch
    {
        // 依台灣日期分組，避免台灣凌晨 0～8 點的資料被算到前一天
        YieldGrouping.Day => TaiwanTime.DateOf(sample.InspectedAtUtc).ToString("yyyy-MM-dd"),
        YieldGrouping.Machine => sample.MachineCode,
        _ => throw new ArgumentOutOfRangeException(nameof(grouping)),
    };

    private static double Ratio(int numerator, int denominator) =>
        denominator == 0 ? 0 : Math.Round((double)numerator / denominator, 4);
}
