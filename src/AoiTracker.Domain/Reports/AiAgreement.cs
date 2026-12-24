namespace AoiTracker.Domain.Reports;

/// <summary>一張影像的 AI 建議，配上那片面板目前（人做的）複判結果與 AOI 機台判的缺陷類型。</summary>
/// <remarks>只放已經拿到建議的影像。</remarks>
public sealed record AiReviewPair(
    long ResultId,
    long ImageId,
    DateTime UploadedAtUtc,
    ReviewStatus AiVerdict,
    DefectType? AiDefectType,
    double AiConfidence,
    DefectType? AoiDefectType,
    ReviewStatus HumanStatus);

/// <param name="AgreementRate">比較片數少於 <see cref="AiEvaluation.MinSampleForRate"/> 時是 null，跟初判評估同一條規則。</param>
public sealed record AiAgreementSummary(
    int Compared,
    int Agreed,
    double? AgreementRate,
    // 兩種不一致分開算：AI 說真不良、人判誤判，跟反過來，代價不一樣
    int AiDefectHumanFalseCall,
    int AiFalseCallHumanDefect);

public static class AiAgreement
{
    /// <summary>
    /// 以「面板」為單位比較：同一片有多張影像時，取最後上傳、且有建議的那張（通常是補拍得比較清楚的）。
    /// 依上傳時間而不是初判時間：舊圖晚一點才重新初判成功，不代表它比較新。前端複判畫面用的是同一個規則。
    /// 只算已經複判完的面板；待複判的還沒有人的判定可以比。
    /// </summary>
    public static AiAgreementSummary Summarize(IReadOnlyCollection<AiReviewPair> pairs)
    {
        var latestPerPanel = LatestReviewedPerPanel(pairs);

        var agreed = latestPerPanel.Count(p => p.AiVerdict == p.HumanStatus);
        return new AiAgreementSummary(
            Compared: latestPerPanel.Count,
            Agreed: agreed,
            AgreementRate: SampleRate.Of(count: agreed, outOf: latestPerPanel.Count).Rate,
            AiDefectHumanFalseCall: latestPerPanel.Count(p => p.AiVerdict == ReviewStatus.ConfirmedDefect && p.HumanStatus == ReviewStatus.FalseCall),
            AiFalseCallHumanDefect: latestPerPanel.Count(p => p.AiVerdict == ReviewStatus.FalseCall && p.HumanStatus == ReviewStatus.ConfirmedDefect));
    }

    /// <summary>
    /// 每片已複判的面板留一個 AI 建議：最後上傳、且有建議的那張影像。一致率與初判評估報表都用這條規則，
    /// 前端複判畫面對照的也是同一張。
    /// </summary>
    public static IReadOnlyList<AiReviewPair> LatestReviewedPerPanel(IReadOnlyCollection<AiReviewPair> pairs) =>
        pairs
            .Where(p => p.HumanStatus is ReviewStatus.ConfirmedDefect or ReviewStatus.FalseCall)
            .GroupBy(p => p.ResultId)
            .Select(g => g.OrderByDescending(p => p.UploadedAtUtc).ThenByDescending(p => p.ImageId).First())
            .ToList();
}
