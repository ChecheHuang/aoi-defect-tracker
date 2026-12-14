using AoiTracker.Domain;
using AoiTracker.Domain.Reports;

namespace AoiTracker.Domain.Tests;

public class YieldCalculatorTests
{
    private static readonly DateOnly Day = new(2026, 12, 13);

    private static YieldBucket Ok(string machine = "AOI-01", DateOnly? day = null, int count = 1) =>
        new(machine, day ?? Day, AoiVerdict.Ok, null, ReviewStatus.NotRequired, count);

    private static YieldBucket Ng(ReviewStatus status, DefectType defect = DefectType.Scratch, string machine = "AOI-01", int count = 1) =>
        new(machine, Day, AoiVerdict.Ng, defect, status, count);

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
    public void 每一列的片數要乘進去_結果跟逐片計算一樣()
    {
        // 跟上一個測試同一批資料，只是先依屬性分組計數，就是資料庫 GROUP BY 傳回來的樣子
        var summary = YieldCalculator.Summarize("all",
        [
            Ok(count: 6),
            Ng(ReviewStatus.Pending),
            Ng(ReviewStatus.ConfirmedDefect),
            Ng(ReviewStatus.FalseCall, count: 2),
        ]);

        Assert.Equal(10, summary.Total);
        Assert.Equal(0.6, summary.AoiYield);
        Assert.Equal(0.8, summary.ActualYield);
        Assert.Equal(0.6667, summary.FalseCallRate);
    }

    [Fact]
    public void 沒有複判資料時誤判率為null_沒有資料時良率為0()
    {
        Assert.Null(YieldCalculator.Summarize("x", [Ok(), Ng(ReviewStatus.Pending)]).FalseCallRate);
        Assert.Equal(0, YieldCalculator.Summarize("empty", []).AoiYield);
    }

    [Fact]
    public void 依日分組並依日期排序()
    {
        var groups = YieldCalculator.GroupBy(YieldGrouping.Day,
            [Ok(day: new DateOnly(2026, 12, 14), count: 3), Ok(count: 2), Ng(ReviewStatus.Pending)]);

        Assert.Equal(["2026-12-13", "2026-12-14"], groups.Select(g => g.Group));
        Assert.Equal(3, groups[0].Total);
        Assert.Equal(3, groups[1].Total);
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
            Ng(ReviewStatus.Pending, DefectType.Scratch, count: 2),
        ]);

        Assert.Equal([new DefectCount(DefectType.Scratch, 2), new DefectCount(DefectType.Mura, 1)], distribution);
    }
}
