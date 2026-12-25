using AoiTracker.Domain;
using AoiTracker.Domain.Alerts;
using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Tests;

public class YieldAlertRulesTests
{
    private static readonly DateOnly Day = new(2026, 12, 10);
    private static readonly AlertThresholds Thresholds = AlertThresholds.Create(
        minActualYield: 0.92, minPanels: 100, falseCallRateIncrease: 0.3, minReviewed: 10, baselineDays: 7);

    private static YieldBucket Bucket(DateOnly date, AoiVerdict verdict, ReviewStatus status, int count, string machine = "AOI-03") =>
        new(MachineCode: machine, TaiwanDate: date, Verdict: verdict, DefectType: verdict == AoiVerdict.Ng ? DefectType.Scratch : null, ReviewStatus: status, Count: count);

    private static YieldBucket Ok(DateOnly date, int count, string machine = "AOI-03") =>
        Bucket(date: date, verdict: AoiVerdict.Ok, status: ReviewStatus.NotRequired, count: count, machine: machine);

    private static YieldBucket Ng(DateOnly date, ReviewStatus status, int count, string machine = "AOI-03") =>
        Bucket(date: date, verdict: AoiVerdict.Ng, status: status, count: count, machine: machine);

    private static IReadOnlyList<AlertFinding> Evaluate(IReadOnlyCollection<YieldBucket> buckets, params MachineDay[] targets) =>
        YieldAlertRules.Evaluate(buckets: buckets, targets: targets, thresholds: Thresholds);

    private static readonly MachineDay Target = new(MachineCode: "AOI-03", TaiwanDate: Day);

    [Fact]
    public void 實際良率低於門檻_告警_訊息寫出良率片數與門檻()
    {
        // 455 / 500 = 91%：待複判的 NG 暫算不良
        var finding = Assert.Single(Evaluate([Ok(Day, 455), Ng(Day, ReviewStatus.Pending, 45)], Target));

        Assert.Equal((AlertRule.LowActualYield, 0.91, 0.92, 500), (finding.Rule, finding.Observed, finding.Threshold, finding.SampleSize));
        Assert.Equal("【良率告警】AOI-03 2026-12-10 實際良率 91.00%（500 片，待複判 45 片暫算不良），低於門檻 92.00%", finding.Message);
    }

    [Fact]
    public void 誤判的面板算回良品_實際良率回到門檻以上就不告警()
    {
        var buckets = new[] { Ok(Day, 455), Ng(Day, ReviewStatus.FalseCall, 30), Ng(Day, ReviewStatus.ConfirmedDefect, 15) };

        Assert.DoesNotContain(Evaluate(buckets, Target), f => f.Rule == AlertRule.LowActualYield);
    }

    [Fact]
    public void 剛好等於門檻不告警_片數不夠不評估()
    {
        Assert.Empty(Evaluate([Ok(Day, 460), Ng(Day, ReviewStatus.Pending, 40)], Target));
        Assert.Empty(Evaluate([Ok(Day, 50), Ng(Day, ReviewStatus.Pending, 49)], Target));
    }

    [Fact]
    public void 只評估指定的機台日_別台別天的資料不影響()
    {
        var buckets = new[]
        {
            Ok(Day, 455), Ng(Day, ReviewStatus.Pending, 45),
            Ok(Day, 400, machine: "AOI-01"), Ng(Day, ReviewStatus.Pending, 100, machine: "AOI-01"),
        };

        Assert.Equal(["AOI-01"], Evaluate(buckets, new MachineDay("AOI-01", Day), new MachineDay("AOI-01", Day)).Select(f => f.MachineCode));
    }

    [Fact]
    public void 誤判率比前幾天的基準高出門檻以上_告警()
    {
        // 前 7 天：20 片已複判、4 片誤判（20%）；當天：10 片已複判、6 片誤判（60%），高出 40 個百分點
        var buckets = new[]
        {
            Ok(Day.AddDays(-3), 200), Ng(Day.AddDays(-3), ReviewStatus.ConfirmedDefect, 16), Ng(Day.AddDays(-3), ReviewStatus.FalseCall, 4),
            Ok(Day, 300), Ng(Day, ReviewStatus.ConfirmedDefect, 4), Ng(Day, ReviewStatus.FalseCall, 6),
        };

        var finding = Assert.Single(Evaluate(buckets, Target));

        Assert.Equal((AlertRule.FalseCallRateSpike, 0.6, 0.5, 10), (finding.Rule, finding.Observed, finding.Threshold, finding.SampleSize));
        Assert.Contains("前 7 天是 20.00%（20 片）", finding.Message);
        Assert.Contains("高出 40.0 個百分點（門檻 30.0）", finding.Message);
    }

    [Fact]
    public void 基準期間不含當天_也不含超過基準天數的日子()
    {
        // 8 天前的資料不算基準；基準期間沒有足夠的已複判片數，就說不出「突然升高」
        var buckets = new[]
        {
            Ok(Day.AddDays(-8), 200), Ng(Day.AddDays(-8), ReviewStatus.ConfirmedDefect, 20),
            Ok(Day, 300), Ng(Day, ReviewStatus.FalseCall, 10),
        };

        Assert.Empty(Evaluate(buckets, Target));
    }

    [Fact]
    public void 當天已複判片數不夠_或增幅不到門檻_不告警()
    {
        var baseline = new[] { Ok(Day.AddDays(-1), 200), Ng(Day.AddDays(-1), ReviewStatus.ConfirmedDefect, 20) };

        Assert.Empty(Evaluate([.. baseline, Ok(Day, 300), Ng(Day, ReviewStatus.FalseCall, 9)], Target));
        Assert.Empty(Evaluate([.. baseline, Ok(Day, 300), Ng(Day, ReviewStatus.FalseCall, 2), Ng(Day, ReviewStatus.ConfirmedDefect, 8)], Target));
    }

    [Theory]
    [InlineData(0, 100, 0.3, 10, 7)]
    [InlineData(1.5, 100, 0.3, 10, 7)]
    [InlineData(0.92, 0, 0.3, 10, 7)]
    [InlineData(0.92, 100, 0, 10, 7)]
    [InlineData(0.92, 100, 0.3, 0, 7)]
    [InlineData(0.92, 100, 0.3, 10, 0)]
    [InlineData(0.92, 100, 0.3, 10, 91)]
    public void 不合理的門檻_建立時就擋下(double minActualYield, int minPanels, double increase, int minReviewed, int baselineDays)
    {
        Assert.Throws<ArgumentException>(() => AlertThresholds.Create(
            minActualYield: minActualYield, minPanels: minPanels, falseCallRateIncrease: increase, minReviewed: minReviewed, baselineDays: baselineDays));
    }

    [Fact]
    public void 機台日用台灣日期_台灣凌晨算當天()
    {
        var day = YieldAlertRules.DayOf(machineCode: "AOI-01", inspectedAtUtc: new DateTime(2026, 12, 9, 16, 30, 0, DateTimeKind.Utc));

        Assert.Equal(new MachineDay("AOI-01", new DateOnly(2026, 12, 10)), day);
    }
}

public class YieldAlertDeliveryTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 1, 0, 0, DateTimeKind.Utc);

    private static YieldAlert NewAlert() => YieldAlert.FromFinding(
        finding: new AlertFinding(Rule: AlertRule.LowActualYield, MachineCode: "AOI-03", TaiwanDate: new DateOnly(2026, 12, 10),
            Observed: 0.9, Threshold: 0.92, SampleSize: 500, Message: "訊息"),
        createdAtUtc: Now);

    [Fact]
    public void 建立後馬上可以送_送的期間不會再被取走_送成功就結束()
    {
        var alert = NewAlert();
        Assert.True(YieldAlert.IsDue(status: alert.DeliveryStatus, nextAttemptAtUtc: alert.NextAttemptAtUtc, nowUtc: Now));

        alert.BeginAttempt(Now);
        Assert.Equal((1, Now + YieldAlert.SendLease), (alert.Attempts, alert.NextAttemptAtUtc));
        Assert.Throws<InvalidOperationException>(() => alert.BeginAttempt(Now.AddSeconds(1)));

        alert.RecordDelivered(Now.AddSeconds(1));
        Assert.Equal((AlertDeliveryStatus.Delivered, Now.AddSeconds(1)), (alert.DeliveryStatus, alert.DeliveredAtUtc));
    }

    [Fact]
    public void 送失敗_記下原因並排下一次_間隔每次加倍_最多10分鐘()
    {
        var alert = NewAlert();
        alert.BeginAttempt(Now);

        alert.RecordFailure(error: "webhook 回應 HTTP 500", nowUtc: Now);

        Assert.Equal((AlertDeliveryStatus.Pending, "webhook 回應 HTTP 500", Now.AddSeconds(30)), (alert.DeliveryStatus, alert.LastError, alert.NextAttemptAtUtc));
        Assert.Equal([30, 60, 120, 240, 480, 600], new[] { 1, 2, 3, 4, 5, 6 }.Select(n => YieldAlert.RetryDelay(n).TotalSeconds));
    }

    [Fact]
    public void 接收端拒收_第一次就放棄_不再排重試()
    {
        var alert = NewAlert();
        alert.BeginAttempt(Now);

        alert.RecordRejected(error: "webhook 回應 HTTP 404");

        Assert.Equal((AlertDeliveryStatus.Failed, 1, "webhook 回應 HTTP 404"), (alert.DeliveryStatus, alert.Attempts, alert.LastError));
        Assert.False(YieldAlert.IsDue(status: alert.DeliveryStatus, nextAttemptAtUtc: alert.NextAttemptAtUtc, nowUtc: Now.AddDays(1)));
    }

    [Fact]
    public void 試滿上限次數都失敗_放棄()
    {
        var alert = NewAlert();
        var now = Now;
        foreach (var _ in Enumerable.Range(0, YieldAlert.MaxAttempts))
        {
            alert.BeginAttempt(now);
            alert.RecordFailure(error: "x", nowUtc: now);
            now = alert.NextAttemptAtUtc;
        }

        Assert.Equal((AlertDeliveryStatus.Failed, YieldAlert.MaxAttempts), (alert.DeliveryStatus, alert.Attempts));
        Assert.False(YieldAlert.IsDue(status: alert.DeliveryStatus, nextAttemptAtUtc: alert.NextAttemptAtUtc, nowUtc: now.AddDays(1)));
    }

    [Fact]
    public void 每次都在送到一半中斷_沒來得及記失敗_次數用完就放棄_不會超過上限()
    {
        var alert = NewAlert();
        var now = Now;
        // 取走後就沒有下文（程序掛掉），租約到了再被取走
        foreach (var _ in Enumerable.Range(0, YieldAlert.MaxAttempts))
        {
            Assert.True(alert.BeginAttempt(now));
            now += YieldAlert.SendLease;
        }

        var sent = alert.BeginAttempt(now);

        Assert.False(sent);
        Assert.Equal((AlertDeliveryStatus.Failed, YieldAlert.MaxAttempts), (alert.DeliveryStatus, alert.Attempts));
        Assert.NotNull(alert.LastError);
    }
}
