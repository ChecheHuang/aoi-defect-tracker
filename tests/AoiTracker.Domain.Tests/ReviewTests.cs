using AoiTracker.Domain;

namespace AoiTracker.Domain.Tests;

public class ReviewTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 4, 0, 0, DateTimeKind.Utc);

    private static InspectionResult Result(ReviewStatus status) => new()
    {
        Id = 7,
        PanelSerial = "P001",
        AoiVerdict = status == ReviewStatus.NotRequired ? AoiVerdict.Ok : AoiVerdict.Ng,
        ReviewStatus = status,
    };

    private static ReviewDecision Decide(ReviewStatus to, ReviewStatus seen, string by = "王小明", string? note = null) =>
        ReviewDecision.Create(status: to, seenStatus: seen, reviewedBy: by, reviewedAtUtc: Now, note: note);

    [Fact]
    public void 待複判的NG片可以複判_並回傳一筆歷史()
    {
        var result = Result(ReviewStatus.Pending);

        var reviewEvent = result.ApplyReview(Decide(to: ReviewStatus.FalseCall, seen: ReviewStatus.Pending, by: " 王小明 ", note: " 灰塵 "));

        Assert.Equal(ReviewStatus.FalseCall, result.ReviewStatus);
        Assert.Equal("王小明", result.ReviewedBy);
        Assert.Equal("灰塵", result.ReviewNote);
        Assert.Equal(
            (7L, ReviewStatus.Pending, ReviewStatus.FalseCall, "王小明", Now, "灰塵"),
            (reviewEvent.ResultId, reviewEvent.FromStatus, reviewEvent.ToStatus, reviewEvent.ReviewedBy, reviewEvent.ReviewedAtUtc, reviewEvent.Note));
    }

    [Fact]
    public void AOI判OK的面板不能複判()
    {
        var result = Result(ReviewStatus.NotRequired);

        Assert.Throws<DomainException>(() =>
            result.ApplyReview(Decide(to: ReviewStatus.ConfirmedDefect, seen: ReviewStatus.NotRequired, note: "理由")));
    }

    [Fact]
    public void 已複判的可以改判_歷史記下改判前後的狀態()
    {
        var result = Result(ReviewStatus.ConfirmedDefect);

        var reviewEvent = result.ApplyReview(
            Decide(to: ReviewStatus.FalseCall, seen: ReviewStatus.ConfirmedDefect, by: "李小華", note: "重看是灰塵"));

        Assert.Equal(ReviewStatus.FalseCall, result.ReviewStatus);
        Assert.Equal("李小華", result.ReviewedBy);
        Assert.Equal((ReviewStatus.ConfirmedDefect, ReviewStatus.FalseCall), (reviewEvent.FromStatus, reviewEvent.ToStatus));
    }

    [Fact]
    public void 改判沒填理由_不允許_狀態不變()
    {
        var result = Result(ReviewStatus.ConfirmedDefect);

        Assert.Throws<DomainException>(() =>
            result.ApplyReview(Decide(to: ReviewStatus.FalseCall, seen: ReviewStatus.ConfirmedDefect, note: "  ")));
        Assert.Equal(ReviewStatus.ConfirmedDefect, result.ReviewStatus);
    }

    [Theory]
    [InlineData(ReviewStatus.ConfirmedDefect)]
    [InlineData(ReviewStatus.FalseCall)]
    public void 複判結果與目前相同_不允許(ReviewStatus current)
    {
        var result = Result(current);

        Assert.Throws<DomainException>(() => result.ApplyReview(Decide(to: current, seen: current, note: "再確認")));
    }

    [Fact]
    public void 送出時看到的狀態已經過期_不允許_就算填了理由也一樣()
    {
        // 畫面上還是待複判，但其實已經被別人判成真不良
        var result = Result(ReviewStatus.ConfirmedDefect);

        Assert.Throws<StaleReviewException>(() =>
            result.ApplyReview(Decide(to: ReviewStatus.FalseCall, seen: ReviewStatus.Pending, note: "我覺得是灰塵")));
        Assert.Equal(ReviewStatus.ConfirmedDefect, result.ReviewStatus);
    }

    [Theory]
    [InlineData(ReviewStatus.Pending)]
    [InlineData(ReviewStatus.NotRequired)]
    public void 複判結果只能是真不良或誤判(ReviewStatus status)
    {
        Assert.Throws<DomainException>(() => Decide(to: status, seen: ReviewStatus.Pending));
    }

    [Fact]
    public void 複判人員必填_時間必須是UTC_備註有長度上限()
    {
        Assert.Throws<DomainException>(() => Decide(to: ReviewStatus.FalseCall, seen: ReviewStatus.Pending, by: "  "));
        Assert.Throws<DomainException>(() => ReviewDecision.Create(
            status: ReviewStatus.FalseCall, seenStatus: ReviewStatus.Pending, reviewedBy: "王小明", reviewedAtUtc: DateTime.Now, note: null));
        Assert.Throws<DomainException>(() => Decide(
            to: ReviewStatus.FalseCall, seen: ReviewStatus.Pending, note: new string('字', ReviewDecision.MaxNoteLength + 1)));
    }
}
