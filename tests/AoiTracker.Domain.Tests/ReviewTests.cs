using AoiTracker.Domain;

namespace AoiTracker.Domain.Tests;

public class ReviewTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 4, 0, 0, DateTimeKind.Utc);

    private static InspectionResult Result(ReviewStatus status) => new()
    {
        PanelSerial = "P001",
        AoiVerdict = status == ReviewStatus.NotRequired ? AoiVerdict.Ok : AoiVerdict.Ng,
        ReviewStatus = status,
    };

    [Fact]
    public void 待複判的NG片可以複判()
    {
        var result = Result(ReviewStatus.Pending);

        result.ApplyReview(ReviewDecision.Create(ReviewStatus.FalseCall, " 王小明 ", Now, " 灰塵 "));

        Assert.Equal(ReviewStatus.FalseCall, result.ReviewStatus);
        Assert.Equal("王小明", result.ReviewedBy);
        Assert.Equal("灰塵", result.ReviewNote);
    }

    [Theory]
    [InlineData(ReviewStatus.NotRequired)]
    [InlineData(ReviewStatus.ConfirmedDefect)]
    [InlineData(ReviewStatus.FalseCall)]
    public void 非待複判狀態不能複判(ReviewStatus current)
    {
        var result = Result(current);

        Assert.Throws<DomainException>(() =>
            result.ApplyReview(ReviewDecision.Create(ReviewStatus.ConfirmedDefect, "王小明", Now, null)));
    }

    [Theory]
    [InlineData(ReviewStatus.Pending)]
    [InlineData(ReviewStatus.NotRequired)]
    public void 複判結果只能是真不良或誤判(ReviewStatus status)
    {
        Assert.Throws<DomainException>(() => ReviewDecision.Create(status, "王小明", Now, null));
    }

    [Fact]
    public void 複判人員必填_時間必須是UTC()
    {
        Assert.Throws<DomainException>(() => ReviewDecision.Create(ReviewStatus.FalseCall, "  ", Now, null));
        Assert.Throws<DomainException>(() => ReviewDecision.Create(ReviewStatus.FalseCall, "王小明", DateTime.Now, null));
    }
}
