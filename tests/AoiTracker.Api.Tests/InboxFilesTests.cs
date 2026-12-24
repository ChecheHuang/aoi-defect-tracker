using AoiTracker.Api.Inbox;

namespace AoiTracker.Api.Tests;

/// <summary>收件夾的命名規則與「寫完了沒」的判斷：純函式，不用資料庫也不用真的檔案。</summary>
public sealed class InboxFilesTests
{
    private static readonly DateTime T0 = new(2026, 12, 24, 1, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StableFor = TimeSpan.FromSeconds(3);
    private static readonly IReadOnlyDictionary<string, InboxObservation> Nothing = new Dictionary<string, InboxObservation>();

    private static InboxFileSnapshot File(string name, long size = 100, int writtenAtSecond = 0) =>
        new(Name: name, SizeBytes: size, LastWriteUtc: T0.AddSeconds(writtenAtSecond));

    [Theory]
    [InlineData("aoi-20261207.csv", InboxFileKind.Csv)]
    [InlineData("AOI-20261207.CSV", InboxFileKind.Csv)]
    [InlineData("P20261207-0001.png", InboxFileKind.Image)]
    [InlineData("P20261207-0001_2.JPG", InboxFileKind.Image)]
    [InlineData("P20261207-0001.jpeg", InboxFileKind.Image)]
    [InlineData("aoi-20261207.csv.tmp", InboxFileKind.Ignored)]
    [InlineData("aoi-20261207.csv.part", InboxFileKind.Ignored)]
    [InlineData(".aoi-20261207.csv", InboxFileKind.Ignored)]
    [InlineData("readme.txt", InboxFileKind.Ignored)]
    [InlineData("P001.gif", InboxFileKind.Ignored)]
    [InlineData("../P001.png", InboxFileKind.Ignored)]
    public void 依檔名分類_暫存檔與不認得的檔案不處理(string name, InboxFileKind expected)
    {
        Assert.Equal(expected, InboxFiles.Classify(name));
    }

    [Theory]
    [InlineData("p20261207-0001.png", "P20261207-0001")]
    [InlineData("P20261207-0001_retake.jpg", "P20261207-0001")]
    [InlineData("aoi.csv", null)]
    public void 影像檔名對應的面板序號_轉大寫(string name, string? expected)
    {
        Assert.Equal(expected, InboxFiles.PanelSerialOf(name));
    }

    [Fact]
    public void 第一次看到的檔案不處理_連續一段時間沒變才算寫完()
    {
        var first = InboxFiles.Observe(previous: Nothing, current: [File("a.csv")], nowUtc: T0, stableFor: StableFor);
        var tooSoon = InboxFiles.Observe(previous: first.Observations, current: [File("a.csv")], nowUtc: T0.AddSeconds(2), stableFor: StableFor);
        var stable = InboxFiles.Observe(previous: tooSoon.Observations, current: [File("a.csv")], nowUtc: T0.AddSeconds(3), stableFor: StableFor);

        Assert.Empty(first.Ready);
        Assert.Empty(tooSoon.Ready);
        Assert.Equal("a.csv", Assert.Single(stable.Ready).Name);
    }

    [Fact]
    public void 大小或修改時間還在變_重新計時_但記得第一次看到的時間()
    {
        var first = InboxFiles.Observe(previous: Nothing, current: [File("a.csv", size: 10)], nowUtc: T0, stableFor: StableFor);
        var growing = InboxFiles.Observe(previous: first.Observations, current: [File("a.csv", size: 20, writtenAtSecond: 4)], nowUtc: T0.AddSeconds(4), stableFor: StableFor);
        var touched = InboxFiles.Observe(previous: growing.Observations, current: [File("a.csv", size: 20, writtenAtSecond: 6)], nowUtc: T0.AddSeconds(6), stableFor: StableFor);
        var done = InboxFiles.Observe(previous: touched.Observations, current: [File("a.csv", size: 20, writtenAtSecond: 6)], nowUtc: T0.AddSeconds(9), stableFor: StableFor);

        Assert.Empty(growing.Ready);
        Assert.Empty(touched.Ready);
        Assert.Equal(T0, Assert.Single(done.Ready).FirstSeenUtc);
    }

    [Fact]
    public void 空檔案不處理_機台可能剛建立還沒寫入()
    {
        var first = InboxFiles.Observe(previous: Nothing, current: [File("a.csv", size: 0)], nowUtc: T0, stableFor: StableFor);
        var later = InboxFiles.Observe(previous: first.Observations, current: [File("a.csv", size: 0)], nowUtc: T0.AddMinutes(1), stableFor: StableFor);

        Assert.Empty(later.Ready);
    }

    [Fact]
    public void 暫存檔不追蹤_同一輪CSV排在影像前面_檔案不見了就忘掉()
    {
        var files = new[] { File("P001.png"), File("b.csv"), File("a.csv"), File("c.csv.tmp") };
        var first = InboxFiles.Observe(previous: Nothing, current: files, nowUtc: T0, stableFor: StableFor);
        var ready = InboxFiles.Observe(previous: first.Observations, current: files, nowUtc: T0.AddSeconds(5), stableFor: StableFor);
        var gone = InboxFiles.Observe(previous: ready.Observations, current: [File("a.csv")], nowUtc: T0.AddSeconds(6), stableFor: StableFor);

        Assert.Equal(["a.csv", "b.csv", "P001.png"], ready.Ready.Select(f => f.Name));
        Assert.DoesNotContain("c.csv.tmp", first.Observations.Keys);
        Assert.Equal(["a.csv"], gone.Observations.Keys);
    }

    [Fact]
    public void 封存檔名加上處理時間_同名檔案再丟一次也不會互蓋()
    {
        Assert.Equal("20261224T010000123Z_a.csv", InboxFiles.ArchivedName(name: "a.csv", processedAtUtc: T0.AddMilliseconds(123)));
    }
}
