using AoiTracker.Domain;
using AoiTracker.Domain.Images;

namespace AoiTracker.Domain.Tests;

public class DefectImageTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 4, 0, 0, DateTimeKind.Utc);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static byte[] Png(params byte[] body) => [.. PngSignature, .. body];

    private static InspectionResult Panel(AoiVerdict verdict) => new()
    {
        Id = 42,
        PanelSerial = "P001",
        AoiVerdict = verdict,
        ReviewStatus = verdict == AoiVerdict.Ng ? ReviewStatus.Pending : ReviewStatus.NotRequired,
    };

    private static DefectImage NewImage() => DefectImage.Create(
        result: Panel(AoiVerdict.Ng), file: ImageFile.Create(Png(1, 2, 3)), storageKey: "2026/12/key.png", uploadedBy: " qa ", uploadedAtUtc: Now);

    private static AiSuggestion Suggestion() =>
        AiSuggestion.Create(verdict: ReviewStatus.ConfirmedDefect, defectType: DefectType.Scratch, confidence: 0.8, reason: "線狀亮痕");

    [Fact]
    public void 依檔案簽章判斷格式_不看檔名()
    {
        var png = ImageFile.Create(Png(1, 2, 3));
        var jpeg = ImageFile.Create([0xFF, 0xD8, 0xFF, 0xE0, 0x00]);

        Assert.Equal(("image/png", ".png", 11L), (png.ContentType, png.Extension, png.SizeBytes));
        Assert.Equal(("image/jpeg", ".jpg"), (jpeg.ContentType, jpeg.Extension));
    }

    [Theory]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 })] // GIF
    [InlineData(new byte[] { 0x3C, 0x68, 0x74, 0x6D, 0x6C, 0x3E })] // 改名成 .png 的 <html>
    [InlineData(new byte[] { 0x89, 0x50, 0x4E })]                   // 只有一半的 PNG 簽章
    public void 不是PNG或JPEG_拒絕(byte[] content)
    {
        var error = Assert.Throws<DomainException>(() => ImageFile.Create(content));

        Assert.Contains("PNG 或 JPEG", error.Message);
    }

    [Fact]
    public void 空檔案與超過上限_拒絕()
    {
        var tooBig = Png(new byte[ImageFile.MaxBytes]);

        Assert.Throws<DomainException>(() => ImageFile.Create([]));
        Assert.Contains("5 MB", Assert.Throws<DomainException>(() => ImageFile.Create(tooBig)).Message);
    }

    [Fact]
    public void 雜湊值是內容的SHA256_建立後改原本的陣列不影響已驗證的內容()
    {
        var source = Png(1, 2, 3);
        var file = ImageFile.Create(source);
        var hashBefore = file.Sha256;

        source[^1] = 99;

        Assert.Equal(3, file.Content.Span[^1]);
        Assert.Equal(hashBefore, ImageFile.Create(Png(1, 2, 3)).Sha256);
        Assert.NotEqual(hashBefore, ImageFile.Create(Png(1, 2, 4)).Sha256);
        Assert.Matches("^[0-9a-f]{64}$", hashBefore);
    }

    [Fact]
    public void OK的面板不能上傳瑕疵影像()
    {
        var error = Assert.Throws<DomainException>(() => DefectImage.Create(
            result: Panel(AoiVerdict.Ok), file: ImageFile.Create(Png()), storageKey: "k", uploadedBy: "qa", uploadedAtUtc: Now));

        Assert.Contains("NG", error.Message);
    }

    [Fact]
    public void 建立時帶入驗證過的中繼資料_AI初判是處理中()
    {
        var image = NewImage();

        Assert.Equal((42L, "image/png", "qa", AiAssessmentStatus.Pending), (image.ResultId, image.ContentType, image.UploadedBy, image.AiStatus));
        Assert.Null(image.AiVerdict);
    }

    [Fact]
    public void 儲存鍵只由系統產生的值組成()
    {
        var key = DefectImage.StorageKeyFor(id: Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), uploadedAtUtc: Now, extension: ".png");

        Assert.Equal("2026/12/0f8fad5bd9cb469fa16570867728950e.png", key);
    }

    [Fact]
    public void 拿到建議後就固定下來_不能再記失敗或重跑()
    {
        var image = NewImage();

        image.RecordSuggestion(suggestion: Suggestion(), model: "gemini-test", assessedAtUtc: Now);

        Assert.Equal((AiAssessmentStatus.Succeeded, ReviewStatus.ConfirmedDefect, DefectType.Scratch, 0.8), (image.AiStatus, image.AiVerdict, image.AiDefectType, image.AiConfidence));
        Assert.False(image.CanReassess);
        Assert.Throws<DomainException>(() => image.RecordFailure(error: "x", assessedAtUtc: Now));
    }

    [Fact]
    public void 失敗後可以重試_錯誤訊息過長時截斷()
    {
        var image = NewImage();

        image.RecordFailure(error: new string('錯', 600), assessedAtUtc: Now);

        Assert.Equal(AiAssessmentStatus.Failed, image.AiStatus);
        Assert.Equal(DefectImage.MaxErrorLength, image.AiError!.Length);
        Assert.True(image.CanReassess);

        image.RecordSuggestion(suggestion: Suggestion(), model: "gemini-test", assessedAtUtc: Now);
        Assert.Null(image.AiError);
    }
}
