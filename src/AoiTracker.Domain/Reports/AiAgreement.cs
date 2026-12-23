namespace AoiTracker.Domain.Reports;

/// <summary>一張影像的 AI 建議，配上那片面板目前（人做的）複判結果。</summary>
public sealed record AiReviewPair(long ResultId, long ImageId, DateTime SuggestedAtUtc, ReviewStatus AiVerdict, ReviewStatus HumanStatus);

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
    /// 以「面板」為單位比較：同一片有多張影像時，取最後一個建議（通常是補拍得比較清楚的那張）。
    /// 只算已經複判完的面板；待複判的還沒有人的判定可以比。
    /// </summary>
    public static AiAgreementSummary Summarize(IReadOnlyCollection<AiReviewPair> pairs)
    {
        var latestPerPanel = pairs
            .Where(p => p.HumanStatus is ReviewStatus.ConfirmedDefect or ReviewStatus.FalseCall)
            .GroupBy(p => p.ResultId)
            .Select(g => g.OrderByDescending(p => p.SuggestedAtUtc).ThenByDescending(p => p.ImageId).First())
            .ToList();

        var agreed = latestPerPanel.Count(p => p.AiVerdict == p.HumanStatus);
        return new AiAgreementSummary(
            Compared: latestPerPanel.Count,
            Agreed: agreed,
            AgreementRate: latestPerPanel.Count == 0 ? null : Math.Round((double)agreed / latestPerPanel.Count, 4),
            AiDefectHumanFalseCall: latestPerPanel.Count(p => p.AiVerdict == ReviewStatus.ConfirmedDefect && p.HumanStatus == ReviewStatus.FalseCall),
            AiFalseCallHumanDefect: latestPerPanel.Count(p => p.AiVerdict == ReviewStatus.FalseCall && p.HumanStatus == ReviewStatus.ConfirmedDefect));
    }
}
