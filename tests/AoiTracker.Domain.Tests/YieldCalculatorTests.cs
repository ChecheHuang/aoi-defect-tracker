using AoiTracker.Domain;
using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Tests;

public class YieldCalculatorTests
{
    private static readonly DateTime Noon = new(2026, 12, 13, 4, 0, 0, DateTimeKind.Utc); // 台灣 12:00

    private static YieldSample Ok(string machine = "AOI-01", DateTime? at = null) =>
        new(machine, at ?? Noon, AoiVerdict.Ok, null, ReviewStatus.NotRequired);

    private static YieldSample Ng(ReviewStatus status, DefectType defect = DefectType.Scratch, string machine = "AOI-01") =>
        new(machine, Noon, AoiVerdict.Ng, defect, status);

    [Fact]
    public void 未複判的NG片暫算不良_誤判會讓實際良率上升()
    {
        var samples = new[]
        {
            Ok(), Ok(), Ok(), Ok(), Ok(), Ok(),
            Ng(ReviewStatus.Pending),
            Ng(ReviewStatus.ConfirmedDefect),
            Ng(ReviewStatus.FalseCall),
            Ng(ReviewStatus.FalseCall),
        };

        var summary = YieldCalculator.Summarize("all", samples);

        Assert.Equal(10, summary.Total);
        Assert.Equal(0.6, summary.AoiYield);
        Assert.Equal(0.8, summary.ActualYield);
        Assert.Equal(0.6667, summary.FalseCallRate);
        Assert.Equal(1, summary.Pending);
    }

    [Fact]
    public void 沒有複判資料時誤判率為null_沒有資料時良率為0()
    {
        Assert.Null(YieldCalculator.Summarize("x", [Ok(), Ng(ReviewStatus.Pending)]).FalseCallRate);
        Assert.Equal(0, YieldCalculator.Summarize("empty", []).AoiYield);
    }

    [Fact]
    public void 依日分組使用台灣日期()
    {
        // UTC 12/12 17:00 = 台灣 12/13 01:00，應算在 12/13
        var lateNightUtc = new DateTime(2026, 12, 12, 17, 0, 0, DateTimeKind.Utc);
        var groups = YieldCalculator.GroupBy(YieldGrouping.Day, [Ok(at: lateNightUtc), Ok(at: Noon)]);

        var day = Assert.Single(groups);
        Assert.Equal("2026-12-13", day.Group);
        Assert.Equal(2, day.Total);
    }

    [Fact]
    public void 依機台分組並依代碼排序()
    {
        var groups = YieldCalculator.GroupBy(YieldGrouping.Machine, [Ok("AOI-02"), Ok("AOI-01"), Ng(ReviewStatus.Pending, machine: "AOI-02")]);

        Assert.Equal(["AOI-01", "AOI-02"], groups.Select(g => g.Group));
        Assert.Equal(0.5, groups[1].AoiYield);
    }

    [Fact]
    public void 缺陷分佈依數量由多到少()
    {
        var distribution = YieldCalculator.DefectDistribution(
        [
            Ok(),
            Ng(ReviewStatus.Pending, DefectType.Mura),
            Ng(ReviewStatus.Pending, DefectType.Scratch),
            Ng(ReviewStatus.Pending, DefectType.Scratch),
        ]);

        Assert.Equal([new DefectCount(DefectType.Scratch, 2), new DefectCount(DefectType.Mura, 1)], distribution);
    }
}
