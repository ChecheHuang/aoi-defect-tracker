using AoiTracker.Domain.Alerts;

namespace AoiTracker.Api.Alerts;

public sealed class AlertOptions
{
    public const string Section = "Alerts";

    /// <summary>incoming webhook 的網址（Slack、Discord 的 /slack 端點、Teams…）。沒設定就停用告警，其他功能不受影響。</summary>
    public string? WebhookUrl { get; set; }
    public double MinActualYield { get; set; } = 0.92;
    public int MinPanels { get; set; } = 100;
    public double FalseCallRateIncrease { get; set; } = 0.3;
    public int MinReviewed { get; set; } = 10;
    public int BaselineDays { get; set; } = 7;

    public bool IsEnabled => !string.IsNullOrWhiteSpace(WebhookUrl);

    public bool HasValidWebhookUrl =>
        !IsEnabled || (Uri.TryCreate(WebhookUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));

    public IReadOnlyList<string> ThresholdProblems() => AlertThresholds.Problems(
        minActualYield: MinActualYield, minPanels: MinPanels, falseCallRateIncrease: FalseCallRateIncrease,
        minReviewed: MinReviewed, baselineDays: BaselineDays);

    public AlertThresholds ToThresholds() => AlertThresholds.Create(
        minActualYield: MinActualYield, minPanels: MinPanels, falseCallRateIncrease: FalseCallRateIncrease,
        minReviewed: MinReviewed, baselineDays: BaselineDays);
}
