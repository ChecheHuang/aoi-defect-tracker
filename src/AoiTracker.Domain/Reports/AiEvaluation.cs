namespace AoiTracker.Domain.Reports;

/// <summary>
/// 一個比例與它的分子分母。分母少於 <see cref="AiEvaluation.MinSampleForRate"/> 時不給百分比（Rate 是 null）：
/// 「3 片裡 2 片一致」寫成 66.67% 看起來很精確，其實換一片結果就差很多，報表上只寫片數。
/// </summary>
public sealed record SampleRate(int Count, int OutOf, double? Rate)
{
    public bool IsSmallSample => OutOf < AiEvaluation.MinSampleForRate;

    public static SampleRate Of(int count, int outOf) =>
        new(Count: count, OutOf: outOf, Rate: outOf < AiEvaluation.MinSampleForRate ? null : Math.Round((double)count / outOf, 4));
}

/// <summary>AI 建議 × 人工判定的 2×2 混淆矩陣（片數）。「真不良」當成陽性。</summary>
public sealed record ConfusionMatrix(int AiDefectHumanDefect, int AiDefectHumanFalseCall, int AiFalseCallHumanDefect, int AiFalseCallHumanFalseCall)
{
    public int Total => AiDefectHumanDefect + AiDefectHumanFalseCall + AiFalseCallHumanDefect + AiFalseCallHumanFalseCall;
    public int Agreed => AiDefectHumanDefect + AiFalseCallHumanFalseCall;

    public static ConfusionMatrix Of(IReadOnlyCollection<AiReviewPair> pairs)
    {
        int CountOf(ReviewStatus ai, ReviewStatus human) => pairs.Count(p => p.AiVerdict == ai && p.HumanStatus == human);
        return new ConfusionMatrix(
            AiDefectHumanDefect: CountOf(ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.ConfirmedDefect),
            AiDefectHumanFalseCall: CountOf(ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.FalseCall),
            AiFalseCallHumanDefect: CountOf(ai: ReviewStatus.FalseCall, human: ReviewStatus.ConfirmedDefect),
            AiFalseCallHumanFalseCall: CountOf(ai: ReviewStatus.FalseCall, human: ReviewStatus.FalseCall));
    }
}

/// <param name="AoiDefectType">AOI 機台判的缺陷類型（人複判時不改類型，所以依機台的分類分組）。</param>
/// <param name="DefectTypeMatch">AI 與人都說是真不良的面板中，AI 猜的缺陷類型跟機台一樣的片數。</param>
public sealed record DefectTypeEvaluation(DefectType? AoiDefectType, ConfusionMatrix Matrix, SampleRate Agreement, SampleRate DefectTypeMatch);

/// <param name="MinConfidence">只採用信心大於等於這個值的建議。</param>
/// <param name="Coverage">達到門檻的片數 ÷ 全部比較的片數：門檻越高，AI 能「自己做主」的面板越少。</param>
/// <param name="Agreement">達到門檻的面板裡，AI 與人一致的比例。</param>
public sealed record ThresholdEvaluation(double MinConfidence, SampleRate Coverage, SampleRate Agreement);

public sealed record AiEvaluationReport(
    int Panels,
    ConfusionMatrix Overall,
    SampleRate Agreement,
    IReadOnlyList<DefectTypeEvaluation> ByDefectType,
    IReadOnlyList<ThresholdEvaluation> Thresholds,
    int MinSampleForRate);

/// <summary>
/// AI 初判評估：AI 建議與人工最終判定的對照，依缺陷類型分開看，以及不同信心門檻下的一致率與涵蓋率。
/// 面板的取法跟一致率相同（<see cref="AiAgreement.LatestReviewedPerPanel"/>）：已複判、最後上傳且有建議的那張。
/// </summary>
public static class AiEvaluation
{
    /// <summary>少於這麼多片就不算百分比。30 是常見的經驗值：再少，一片的差別就會讓比例跳好幾個百分點。</summary>
    public const int MinSampleForRate = 30;

    public static readonly IReadOnlyList<double> DefaultThresholds = [0.5, 0.7, 0.9];

    public static AiEvaluationReport Evaluate(IReadOnlyCollection<AiReviewPair> pairs, IReadOnlyList<double> thresholds)
    {
        if (thresholds.Any(t => double.IsNaN(t) || t is < 0 or > 1))
            throw new DomainException("信心門檻必須介於 0 與 1");

        var panels = AiAgreement.LatestReviewedPerPanel(pairs);
        var overall = ConfusionMatrix.Of(panels);

        return new AiEvaluationReport(
            Panels: panels.Count,
            Overall: overall,
            Agreement: SampleRate.Of(count: overall.Agreed, outOf: overall.Total),
            ByDefectType: panels
                .GroupBy(p => p.AoiDefectType)
                .OrderBy(g => g.Key)
                .Select(g => ByDefectType(aoiDefectType: g.Key, panels: g.ToList()))
                .ToList(),
            Thresholds: thresholds
                .Distinct()
                .Order()
                .Select(t => AtThreshold(minConfidence: t, panels: panels))
                .ToList(),
            MinSampleForRate: MinSampleForRate);
    }

    private static DefectTypeEvaluation ByDefectType(DefectType? aoiDefectType, IReadOnlyCollection<AiReviewPair> panels)
    {
        var matrix = ConfusionMatrix.Of(panels);
        // 類型只在「大家都說是真不良」時比：AI 說誤判就沒有類型，人判誤判則機台的類型本身就不成立
        var bothDefect = panels.Where(p => p.AiVerdict == ReviewStatus.ConfirmedDefect && p.HumanStatus == ReviewStatus.ConfirmedDefect).ToList();
        return new DefectTypeEvaluation(
            AoiDefectType: aoiDefectType,
            Matrix: matrix,
            Agreement: SampleRate.Of(count: matrix.Agreed, outOf: matrix.Total),
            DefectTypeMatch: SampleRate.Of(count: bothDefect.Count(p => p.AiDefectType == p.AoiDefectType), outOf: bothDefect.Count));
    }

    private static ThresholdEvaluation AtThreshold(double minConfidence, IReadOnlyCollection<AiReviewPair> panels)
    {
        var covered = panels.Where(p => p.AiConfidence >= minConfidence).ToList();
        return new ThresholdEvaluation(
            MinConfidence: minConfidence,
            Coverage: SampleRate.Of(count: covered.Count, outOf: panels.Count),
            Agreement: SampleRate.Of(count: covered.Count(p => p.AiVerdict == p.HumanStatus), outOf: covered.Count));
    }
}
