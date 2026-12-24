using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Alerts;

public enum AlertRule
{
    /// <summary>某機台某日的實際良率低於門檻。</summary>
    LowActualYield,
    /// <summary>某機台某日的誤判率（人工複判確認的 AOI 誤判比例）比前幾天的基準高出門檻以上。</summary>
    FalseCallRateSpike,
}

/// <summary>一台機台的一個台灣日期：告警以這個為單位評估與去重。</summary>
public sealed record MachineDay(string MachineCode, DateOnly TaiwanDate);

/// <summary>規則判斷出的一個告警事件。Message 是要送出去的文字。</summary>
public sealed record AlertFinding(AlertRule Rule, string MachineCode, DateOnly TaiwanDate, double Observed, double Threshold, int SampleSize, string Message);

/// <summary>告警門檻。只能用 <see cref="Create"/> 建立，拿到就代表數值都合理。</summary>
public sealed record AlertThresholds
{
    /// <summary>實際良率低於這個值就告警（0～1）。</summary>
    public double MinActualYield { get; }
    /// <summary>當天至少要有這麼多片才評估良率：片數太少，一兩片不良就會讓良率掉很多。</summary>
    public int MinPanels { get; }
    /// <summary>誤判率比基準高出這麼多（0～1，0.3 = 30 個百分點）就告警。</summary>
    public double FalseCallRateIncrease { get; }
    /// <summary>當天與基準期間都至少要有這麼多片已複判，才比較誤判率。</summary>
    public int MinReviewed { get; }
    /// <summary>基準是前幾天（不含當天）的誤判率。</summary>
    public int BaselineDays { get; }

    private const int MaxBaselineDays = 90;

    private AlertThresholds(double minActualYield, int minPanels, double falseCallRateIncrease, int minReviewed, int baselineDays)
    {
        MinActualYield = minActualYield;
        MinPanels = minPanels;
        FalseCallRateIncrease = falseCallRateIncrease;
        MinReviewed = minReviewed;
        BaselineDays = baselineDays;
    }

    /// <summary>不合理的設定列出原因；空的代表都合理。</summary>
    public static IReadOnlyList<string> Problems(double minActualYield, int minPanels, double falseCallRateIncrease, int minReviewed, int baselineDays) =>
        new (bool IsBad, string Reason)[]
        {
            (double.IsNaN(minActualYield) || minActualYield is <= 0 or > 1, "實際良率門檻要介於 0（不含）與 1"),
            (minPanels < 1, "最少片數要是正整數"),
            (double.IsNaN(falseCallRateIncrease) || falseCallRateIncrease is <= 0 or > 1, "誤判率增幅要介於 0（不含）與 1"),
            (minReviewed < 1, "最少複判片數要是正整數"),
            (baselineDays is < 1 or > MaxBaselineDays, $"基準天數要介於 1 與 {MaxBaselineDays}"),
        }
        .Where(c => c.IsBad)
        .Select(c => c.Reason)
        .ToList();

    public static AlertThresholds Create(double minActualYield, int minPanels, double falseCallRateIncrease, int minReviewed, int baselineDays)
    {
        var problems = Problems(minActualYield: minActualYield, minPanels: minPanels, falseCallRateIncrease: falseCallRateIncrease, minReviewed: minReviewed, baselineDays: baselineDays);
        if (problems.Count > 0) throw new ArgumentException($"告警門檻設定不合理：{string.Join("；", problems)}");
        return new AlertThresholds(minActualYield, minPanels, falseCallRateIncrease, minReviewed, baselineDays);
    }
}

/// <summary>
/// 良率異常告警的規則，全部是純函式：輸入是資料庫 GROUP BY 出來的 bucket（跟報表同一份），輸出是要通知的事件。
/// 「要不要通知、通知過了沒」在外層用資料庫的唯一鍵處理，這裡只判斷「有沒有異常」。
/// </summary>
public static class YieldAlertRules
{
    /// <param name="buckets">至少涵蓋每個 target 當天與前 <see cref="AlertThresholds.BaselineDays"/> 天的資料。</param>
    /// <param name="targets">這次有變動的機台與日期（剛匯入、剛複判的）。</param>
    public static IReadOnlyList<AlertFinding> Evaluate(IReadOnlyCollection<YieldBucket> buckets, IReadOnlyCollection<MachineDay> targets, AlertThresholds thresholds) =>
        targets
            .Distinct()
            .OrderBy(t => t.TaiwanDate)
            .ThenBy(t => t.MachineCode, StringComparer.Ordinal)
            .SelectMany(t => new[]
            {
                LowActualYield(buckets: buckets, target: t, thresholds: thresholds),
                FalseCallRateSpike(buckets: buckets, target: t, thresholds: thresholds),
            })
            .OfType<AlertFinding>()
            .ToList();

    /// <summary>台灣日期。</summary>
    public static MachineDay DayOf(string machineCode, DateTime inspectedAtUtc) =>
        new(MachineCode: machineCode, TaiwanDate: TaiwanTime.DateOf(inspectedAtUtc));

    private static AlertFinding? LowActualYield(IReadOnlyCollection<YieldBucket> buckets, MachineDay target, AlertThresholds thresholds)
    {
        var day = Summarize(buckets: buckets, machineCode: target.MachineCode, from: target.TaiwanDate, to: target.TaiwanDate);
        if (day.Total < thresholds.MinPanels || day.ActualYield >= thresholds.MinActualYield) return null;

        return new AlertFinding(
            Rule: AlertRule.LowActualYield,
            MachineCode: target.MachineCode,
            TaiwanDate: target.TaiwanDate,
            Observed: day.ActualYield,
            Threshold: thresholds.MinActualYield,
            SampleSize: day.Total,
            Message: $"【良率告警】{target.MachineCode} {target.TaiwanDate:yyyy-MM-dd} 實際良率 {Percent(day.ActualYield)}（{day.Total} 片，"
                     + $"待複判 {day.Pending} 片暫算不良），低於門檻 {Percent(thresholds.MinActualYield)}");
    }

    private static AlertFinding? FalseCallRateSpike(IReadOnlyCollection<YieldBucket> buckets, MachineDay target, AlertThresholds thresholds)
    {
        var day = Summarize(buckets: buckets, machineCode: target.MachineCode, from: target.TaiwanDate, to: target.TaiwanDate);
        var baseline = Summarize(
            buckets: buckets, machineCode: target.MachineCode,
            from: target.TaiwanDate.AddDays(-thresholds.BaselineDays), to: target.TaiwanDate.AddDays(-1));
        // 沒有足夠的基準就說不出「突然升高」，不告警
        if (Reviewed(day) < thresholds.MinReviewed || Reviewed(baseline) < thresholds.MinReviewed) return null;

        var rate = day.FalseCallRate!.Value;
        var baselineRate = baseline.FalseCallRate!.Value;
        var limit = Math.Round(baselineRate + thresholds.FalseCallRateIncrease, 4);
        if (rate < limit) return null;

        return new AlertFinding(
            Rule: AlertRule.FalseCallRateSpike,
            MachineCode: target.MachineCode,
            TaiwanDate: target.TaiwanDate,
            Observed: rate,
            Threshold: limit,
            SampleSize: Reviewed(day),
            Message: $"【誤判率告警】{target.MachineCode} {target.TaiwanDate:yyyy-MM-dd} 誤判率 {Percent(rate)}（已複判 {Reviewed(day)} 片），"
                     + $"前 {thresholds.BaselineDays} 天是 {Percent(baselineRate)}（{Reviewed(baseline)} 片），"
                     + $"高出 {Points(rate - baselineRate)} 個百分點（門檻 {Points(thresholds.FalseCallRateIncrease)}）；AOI 可能過判，請檢查機台設定");
    }

    private static YieldSummary Summarize(IReadOnlyCollection<YieldBucket> buckets, string machineCode, DateOnly from, DateOnly to) =>
        YieldCalculator.Summarize(
            group: machineCode,
            buckets: buckets.Where(b => b.MachineCode == machineCode && b.TaiwanDate >= from && b.TaiwanDate <= to).ToList());

    private static int Reviewed(YieldSummary summary) => summary.ConfirmedDefect + summary.FalseCall;

    private static string Percent(double ratio) => $"{ratio * 100:0.00}%";

    private static string Points(double ratio) => $"{ratio * 100:0.0}";
}
