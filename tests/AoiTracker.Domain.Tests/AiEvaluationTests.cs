using AoiTracker.Domain;
using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Tests;

public class AiEvaluationTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
    private const ReviewStatus Defect = ReviewStatus.ConfirmedDefect;
    private const ReviewStatus FalseCall = ReviewStatus.FalseCall;

    private static AiReviewPair Pair(
        long resultId, ReviewStatus ai, ReviewStatus human, double confidence = 0.8,
        DefectType aoi = DefectType.Scratch, DefectType? aiType = null, int minutes = 0, long? imageId = null) =>
        new(ResultId: resultId, ImageId: imageId ?? resultId, UploadedAtUtc: T0.AddMinutes(minutes), AiVerdict: ai,
            AiDefectType: ai == Defect ? aiType ?? aoi : null, AiConfidence: confidence, AoiDefectType: aoi, HumanStatus: human);

    // n 片一模一樣的面板，序號從 firstId 開始
    private static IEnumerable<AiReviewPair> Many(int count, long firstId, ReviewStatus ai, ReviewStatus human, double confidence = 0.8) =>
        Enumerable.Range(0, count).Select(i => Pair(resultId: firstId + i, ai: ai, human: human, confidence: confidence));

    private static AiEvaluationReport Evaluate(params AiReviewPair[] pairs) =>
        AiEvaluation.Evaluate(pairs: pairs, thresholds: AiEvaluation.DefaultThresholds);

    [Fact]
    public void 混淆矩陣依AI建議與人工判定的四種組合計數()
    {
        var report = Evaluate(
            Pair(resultId: 1, ai: Defect, human: Defect),
            Pair(resultId: 2, ai: Defect, human: Defect),
            Pair(resultId: 3, ai: Defect, human: FalseCall),
            Pair(resultId: 4, ai: FalseCall, human: Defect),
            Pair(resultId: 5, ai: FalseCall, human: FalseCall));

        Assert.Equal(new ConfusionMatrix(AiDefectHumanDefect: 2, AiDefectHumanFalseCall: 1, AiFalseCallHumanDefect: 1, AiFalseCallHumanFalseCall: 1), report.Overall);
        Assert.Equal((5, 3), (report.Overall.Total, report.Overall.Agreed));
        Assert.Equal(5, report.Panels);
    }

    [Fact]
    public void 跟一致率同一個取圖規則_每片取最後上傳的那張_待複判的不算()
    {
        var report = Evaluate(
            Pair(resultId: 1, ai: Defect, human: FalseCall, minutes: 0, imageId: 10),
            Pair(resultId: 1, ai: FalseCall, human: FalseCall, minutes: 5, imageId: 11),
            Pair(resultId: 2, ai: Defect, human: ReviewStatus.Pending));

        Assert.Equal(1, report.Panels);
        Assert.Equal(1, report.Overall.AiFalseCallHumanFalseCall);
        Assert.Equal(0, report.Overall.AiDefectHumanFalseCall);
    }

    [Fact]
    public void 依AOI缺陷類型分組_缺陷類型一致只在AI與人都判真不良時比()
    {
        var report = Evaluate(
            Pair(resultId: 1, ai: Defect, human: Defect, aoi: DefectType.Scratch, aiType: DefectType.Scratch),
            Pair(resultId: 2, ai: Defect, human: Defect, aoi: DefectType.Scratch, aiType: DefectType.Particle),
            Pair(resultId: 3, ai: Defect, human: FalseCall, aoi: DefectType.Scratch, aiType: DefectType.Scratch),
            Pair(resultId: 4, ai: FalseCall, human: FalseCall, aoi: DefectType.Mura));

        Assert.Equal([DefectType.Scratch, DefectType.Mura], report.ByDefectType.Select(d => d.AoiDefectType));
        var scratch = report.ByDefectType[0];
        Assert.Equal((3, 2), (scratch.Matrix.Total, scratch.Agreement.Count));
        Assert.Equal((1, 2), (scratch.DefectTypeMatch.Count, scratch.DefectTypeMatch.OutOf));
        Assert.Equal((0, 0), (report.ByDefectType[1].DefectTypeMatch.Count, report.ByDefectType[1].DefectTypeMatch.OutOf));
    }

    [Fact]
    public void 信心門檻越高涵蓋越少_一致率只算達到門檻的面板()
    {
        // 40 片信心 0.95 全部一致；30 片信心 0.75 一半一致；10 片信心 0.6 全部不一致
        var pairs = Many(count: 40, firstId: 1, ai: Defect, human: Defect, confidence: 0.95)
            .Concat(Many(count: 15, firstId: 100, ai: Defect, human: Defect, confidence: 0.75))
            .Concat(Many(count: 15, firstId: 200, ai: Defect, human: FalseCall, confidence: 0.75))
            .Concat(Many(count: 10, firstId: 300, ai: FalseCall, human: Defect, confidence: 0.6))
            .ToArray();

        var thresholds = Evaluate(pairs).Thresholds;

        Assert.Equal([0.5, 0.7, 0.9], thresholds.Select(t => t.MinConfidence));
        Assert.Equal(new SampleRate(Count: 80, OutOf: 80, Rate: 1), thresholds[0].Coverage);
        Assert.Equal(new SampleRate(Count: 55, OutOf: 80, Rate: 0.6875), thresholds[0].Agreement);
        Assert.Equal(new SampleRate(Count: 70, OutOf: 80, Rate: 0.875), thresholds[1].Coverage);
        Assert.Equal(new SampleRate(Count: 55, OutOf: 70, Rate: 0.7857), thresholds[1].Agreement);
        Assert.Equal(new SampleRate(Count: 40, OutOf: 80, Rate: 0.5), thresholds[2].Coverage);
        Assert.Equal(new SampleRate(Count: 40, OutOf: 40, Rate: 1), thresholds[2].Agreement);
    }

    [Fact]
    public void 信心剛好等於門檻_算達到門檻()
    {
        var report = Evaluate(Pair(resultId: 1, ai: Defect, human: Defect, confidence: 0.9));

        Assert.Equal(1, report.Thresholds.Single(t => t.MinConfidence == 0.9).Coverage.Count);
    }

    [Fact]
    public void 分母少於30片_不給百分比只給片數()
    {
        var small = Evaluate([.. Many(count: 29, firstId: 1, ai: Defect, human: Defect)]);
        var enough = Evaluate([.. Many(count: 30, firstId: 1, ai: Defect, human: Defect)]);

        Assert.Equal(new SampleRate(Count: 29, OutOf: 29, Rate: null), small.Agreement);
        Assert.True(small.Agreement.IsSmallSample);
        Assert.Equal(new SampleRate(Count: 30, OutOf: 30, Rate: 1), enough.Agreement);
        Assert.False(enough.Agreement.IsSmallSample);
        Assert.Equal(AiEvaluation.MinSampleForRate, small.MinSampleForRate);
    }

    [Fact]
    public void 沒有任何可比的面板_全部是零且沒有百分比()
    {
        var report = Evaluate();

        Assert.Equal(0, report.Panels);
        Assert.Empty(report.ByDefectType);
        Assert.All(report.Thresholds, t => Assert.Equal(new SampleRate(Count: 0, OutOf: 0, Rate: null), t.Agreement));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void 門檻不在0到1之間_拒絕(double threshold)
    {
        Assert.Throws<DomainException>(() => AiEvaluation.Evaluate(pairs: [], thresholds: [threshold]));
    }
}
