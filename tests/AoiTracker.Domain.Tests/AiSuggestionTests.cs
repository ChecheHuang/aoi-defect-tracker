using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Tests;

public class AiSuggestionTests
{
    [Fact]
    public void 解析模型回傳的JSON()
    {
        var suggestion = AiSuggestion.FromModelJson("""{"verdict":"ConfirmedDefect","defectType":"Scratch","confidence":0.876543,"reason":" 細長亮線 "}""");

        Assert.Equal((ReviewStatus.ConfirmedDefect, DefectType.Scratch, 0.8765, "細長亮線"),
            (suggestion.Verdict, suggestion.DefectType, suggestion.Confidence, suggestion.Reason));
    }

    [Fact]
    public void 誤判時缺陷類型None視為沒有缺陷()
    {
        var suggestion = AiSuggestion.FromModelJson("""{"verdict":"FalseCall","defectType":"None","confidence":0.9,"reason":"看不出缺陷"}""");

        Assert.Equal(ReviewStatus.FalseCall, suggestion.Verdict);
        Assert.Null(suggestion.DefectType);
    }

    [Theory]
    [InlineData("""{"verdict":"Pending","defectType":"None","confidence":0.5,"reason":""}""")]       // 只能建議真不良或誤判
    [InlineData("""{"verdict":"2","defectType":"None","confidence":0.5,"reason":""}""")]             // 數字不算合法的列舉
    [InlineData("""{"verdict":"ConfirmedDefect","defectType":"Crack","confidence":0.5,"reason":""}""")]
    [InlineData("""{"verdict":"ConfirmedDefect","defectType":"None","confidence":0.5,"reason":""}""")] // 真不良要說是哪種缺陷
    [InlineData("""{"verdict":"FalseCall","defectType":"None","confidence":1.5,"reason":""}""")]
    [InlineData("""{"verdict":"FalseCall","defectType":"None","confidence":"high","reason":""}""")]
    [InlineData("""{"defectType":"None","confidence":0.5}""")]
    [InlineData("""["FalseCall"]""")]
    [InlineData("這張圖看起來是誤判")]
    public void 不合格式的回應_丟AiResponseException而不是DomainException(string json)
    {
        Assert.Throws<AiResponseException>(() => AiSuggestion.FromModelJson(json));
    }

    [Fact]
    public void 理由太長就截斷()
    {
        var suggestion = AiSuggestion.Create(verdict: ReviewStatus.FalseCall, defectType: null, confidence: 0.5, reason: new string('字', 600));

        Assert.Equal(AiSuggestion.MaxReasonLength, suggestion.Reason.Length);
    }
}

public class AiAgreementTests
{
    private static readonly DateTime T0 = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);

    private static AiReviewPair Pair(long resultId, ReviewStatus ai, ReviewStatus human, int minutes = 0, long imageId = 1) =>
        new(ResultId: resultId, ImageId: imageId, UploadedAtUtc: T0.AddMinutes(minutes), AiVerdict: ai,
            AiDefectType: ai == ReviewStatus.ConfirmedDefect ? DefectType.Scratch : null, AiConfidence: 0.8,
            AoiDefectType: DefectType.Scratch, HumanStatus: human);

    [Fact]
    public void 以面板為單位_同一片多張影像取最後上傳的那張()
    {
        var summary = AiAgreement.Summarize([
            Pair(resultId: 1, ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.FalseCall, minutes: 0),
            Pair(resultId: 1, ai: ReviewStatus.FalseCall, human: ReviewStatus.FalseCall, minutes: 5, imageId: 2),
            Pair(resultId: 2, ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.FalseCall),
            Pair(resultId: 3, ai: ReviewStatus.FalseCall, human: ReviewStatus.ConfirmedDefect),
            Pair(resultId: 4, ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.ConfirmedDefect),
        ]);

        // 只有 4 片：不給百分比
        Assert.Equal(new AiAgreementSummary(Compared: 4, Agreed: 2, AgreementRate: null, AiDefectHumanFalseCall: 1, AiFalseCallHumanDefect: 1), summary);
    }

    [Fact]
    public void 比較片數夠多才算一致率()
    {
        var pairs = Enumerable.Range(1, 30)
            .Select(i => Pair(resultId: i, ai: ReviewStatus.ConfirmedDefect, human: i <= 24 ? ReviewStatus.ConfirmedDefect : ReviewStatus.FalseCall))
            .ToList();

        Assert.Equal(0.8, AiAgreement.Summarize(pairs).AgreementRate);
    }

    [Fact]
    public void 舊圖比較晚才重新初判成功_仍以上傳較晚的那張為準()
    {
        // 第 1 張先上傳、初判失敗，第 2 張後上傳就成功；之後第 1 張重新初判成功。比的是第 2 張
        var older = Pair(resultId: 1, ai: ReviewStatus.ConfirmedDefect, human: ReviewStatus.FalseCall, minutes: 0, imageId: 1);
        var newer = Pair(resultId: 1, ai: ReviewStatus.FalseCall, human: ReviewStatus.FalseCall, minutes: 5, imageId: 2);

        var summary = AiAgreement.Summarize([newer, older]);

        Assert.Equal((1, 1), (summary.Compared, summary.Agreed));
    }

    [Fact]
    public void 還沒複判的面板不算_沒有可比的時候一致率是null()
    {
        var summary = AiAgreement.Summarize([Pair(resultId: 1, ai: ReviewStatus.FalseCall, human: ReviewStatus.Pending)]);

        Assert.Equal(0, summary.Compared);
        Assert.Null(summary.AgreementRate);
    }
}
