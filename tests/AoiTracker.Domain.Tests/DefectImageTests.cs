using AoiTracker.Domain;
using AoiTracker.Domain.Images;

namespace AoiTracker.Domain.Tests;

/// <summary>測試用的最小影像檔頭：只要簽章與記錄長寬的那一段，後面的內容不會被解碼。</summary>
public static class TestImages
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // 簽章 + IHDR（長度 13、型別、寬、高、bit depth 等 5 bytes、CRC 4 bytes；CRC 不檢查）
    public static byte[] Png(int width = 64, int height = 48, params byte[] body) =>
        [.. PngSignature, 0, 0, 0, 13, .. "IHDR"u8, .. BigEndian32(width), .. BigEndian32(height), 8, 0, 0, 0, 0, 0, 0, 0, 0, .. body];

    // SOI + APP0（JFIF，長度 16）+ SOF0（長度 17：精度、高、寬、3 個色彩分量）
    public static byte[] Jpeg(int width = 64, int height = 48) =>
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
        0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width,
        0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        0xFF, 0xD9,
    ];

    private static byte[] BigEndian32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}

public class DefectImageTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 4, 0, 0, DateTimeKind.Utc);

    private static InspectionResult Panel(AoiVerdict verdict) => new()
    {
        Id = 42,
        PanelSerial = "P001",
        AoiVerdict = verdict,
        ReviewStatus = verdict == AoiVerdict.Ng ? ReviewStatus.Pending : ReviewStatus.NotRequired,
    };

    private static DefectImage NewImage() => DefectImage.Create(
        result: Panel(AoiVerdict.Ng), file: ImageFile.Create(TestImages.Png(body: [1, 2, 3])), storageKey: "2026/12/key.png", uploadedBy: " qa ", uploadedAtUtc: Now);

    private static AiSuggestion Suggestion() =>
        AiSuggestion.Create(verdict: ReviewStatus.ConfirmedDefect, defectType: DefectType.Scratch, confidence: 0.8, reason: "線狀亮痕");

    [Fact]
    public void 依檔案簽章判斷格式並讀出長寬_不看檔名()
    {
        var png = ImageFile.Create(TestImages.Png(width: 512, height: 384));
        var jpeg = ImageFile.Create(TestImages.Jpeg(width: 1920, height: 1080));

        Assert.Equal(("image/png", ".png", 512, 384), (png.ContentType, png.Extension, png.Width, png.Height));
        Assert.Equal(("image/jpeg", ".jpg", 1920, 1080), (jpeg.ContentType, jpeg.Extension, jpeg.Width, jpeg.Height));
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

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 })] // PNG 簽章後面沒有 IHDR
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02 })]                     // JPEG 沒有 SOF 就開始影像資料
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x00 })]                     // JPEG 段落長度不合理
    public void 簽章對但讀不到長寬_拒絕(byte[] content)
    {
        var error = Assert.Throws<DomainException>(() => ImageFile.Create(content));

        Assert.Contains("長寬", error.Message);
    }

    [Theory]
    [InlineData(10_001, 10)]
    [InlineData(10, 10_001)]
    [InlineData(8_000, 8_000)] // 單邊沒超過，但總像素 6400 萬超過 5000 萬
    public void 長寬或總像素超過上限_拒絕(int width, int height)
    {
        Assert.Contains("影像太大", Assert.Throws<DomainException>(() => ImageFile.Create(TestImages.Png(width: width, height: height))).Message);
        Assert.Contains("影像太大", Assert.Throws<DomainException>(() => ImageFile.Create(TestImages.Jpeg(width: Math.Min(width, 65535), height: Math.Min(height, 65535)))).Message);
    }

    [Fact]
    public void 空檔案與超過上限_拒絕()
    {
        var tooBig = TestImages.Png(body: new byte[ImageFile.MaxBytes]);

        Assert.Throws<DomainException>(() => ImageFile.Create([]));
        Assert.Contains("5 MB", Assert.Throws<DomainException>(() => ImageFile.Create(tooBig)).Message);
    }

    [Fact]
    public void 雜湊值是內容的SHA256_建立後改原本的陣列不影響已驗證的內容()
    {
        var source = TestImages.Png(body: [1, 2, 3]);
        var file = ImageFile.Create(source);
        var hashBefore = file.Sha256;

        source[^1] = 99;

        Assert.Equal(3, file.Content.Span[^1]);
        Assert.Equal(hashBefore, ImageFile.Create(TestImages.Png(body: [1, 2, 3])).Sha256);
        Assert.NotEqual(hashBefore, ImageFile.Create(TestImages.Png(body: [1, 2, 4])).Sha256);
        Assert.Matches("^[0-9a-f]{64}$", hashBefore);
    }

    [Fact]
    public void OK的面板不能上傳瑕疵影像()
    {
        var error = Assert.Throws<DomainException>(() => DefectImage.Create(
            result: Panel(AoiVerdict.Ok), file: ImageFile.Create(TestImages.Png()), storageKey: "k", uploadedBy: "qa", uploadedAtUtc: Now));

        Assert.Contains("NG", error.Message);
    }

    [Fact]
    public void 建立時帶入驗證過的中繼資料_AI初判排進佇列_排隊時間是上傳時間()
    {
        var image = NewImage();

        Assert.Equal((42L, "image/png", "qa", AiAssessmentStatus.Queued), (image.ResultId, image.ContentType, image.UploadedBy, image.AiStatus));
        Assert.Equal(Now, image.AiRequestedAtUtc);
        Assert.Null(image.AiVerdict);
    }

    [Fact]
    public void 儲存鍵只由系統產生的值組成()
    {
        var key = DefectImage.StorageKeyFor(id: Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), uploadedAtUtc: Now, extension: ".png");

        Assert.Equal("2026/12/0f8fad5bd9cb469fa16570867728950e.png", key);
    }

    [Fact]
    public void worker取走後才寫得進結果_取走時間記在AiRequestedAtUtc()
    {
        var image = NewImage();

        // 還在排隊：不能直接寫結果，一定要先被 worker 取走
        Assert.Throws<InvalidOperationException>(() => image.RecordSuggestion(suggestion: Suggestion(), model: "m", assessedAtUtc: Now));

        image.BeginProcessing(Now.AddSeconds(3));
        Assert.Equal((AiAssessmentStatus.Processing, Now.AddSeconds(3)), (image.AiStatus, image.AiRequestedAtUtc));
        // 已經有 worker 在處理、還沒逾時：別的 worker 搶不走
        Assert.Throws<AssessmentInProgressException>(() => image.BeginProcessing(Now.AddSeconds(4)));
    }

    [Fact]
    public void 拿到建議後就固定下來_不能重新初判也不能再寫結果()
    {
        var image = NewImage();
        image.BeginProcessing(Now);

        image.RecordSuggestion(suggestion: Suggestion(), model: "gemini-test", assessedAtUtc: Now);

        Assert.Equal((AiAssessmentStatus.Succeeded, ReviewStatus.ConfirmedDefect, DefectType.Scratch, 0.8), (image.AiStatus, image.AiVerdict, image.AiDefectType, image.AiConfidence));
        Assert.Throws<DomainException>(() => image.BeginReassessment(Now.AddHours(1)));
        Assert.Throws<AssessmentInProgressException>(() => image.BeginProcessing(Now.AddHours(1)));
        Assert.Throws<InvalidOperationException>(() => image.RecordFailure(error: "x", assessedAtUtc: Now));
    }

    [Fact]
    public void 排隊中不能重新初判_worker會處理它()
    {
        var image = NewImage();

        Assert.Throws<AssessmentInProgressException>(() => image.BeginReassessment(Now.AddHours(1)));
    }

    [Fact]
    public void 處理中還沒逾時_不能重新初判_逾時後重新排隊()
    {
        var image = NewImage();
        image.BeginProcessing(Now);

        Assert.Throws<AssessmentInProgressException>(() => image.BeginReassessment(Now + DefectImage.StaleAfter - TimeSpan.FromSeconds(1)));

        var takeOver = Now + DefectImage.StaleAfter + TimeSpan.FromSeconds(1);
        image.BeginReassessment(takeOver);
        Assert.Equal((AiAssessmentStatus.Queued, takeOver), (image.AiStatus, image.AiRequestedAtUtc));
    }

    [Fact]
    public void 處理中卡太久_另一個worker可以直接接手()
    {
        var image = NewImage();
        image.BeginProcessing(Now);

        var takeOver = Now + DefectImage.StaleAfter;
        image.BeginProcessing(takeOver);

        Assert.Equal((AiAssessmentStatus.Processing, takeOver), (image.AiStatus, image.AiRequestedAtUtc));
    }

    [Theory]
    [InlineData(AiAssessmentStatus.Failed, 0, true)]
    [InlineData(AiAssessmentStatus.NotConfigured, 0, true)]
    [InlineData(AiAssessmentStatus.Succeeded, 3600, false)]
    [InlineData(AiAssessmentStatus.Queued, 3600, false)]
    [InlineData(AiAssessmentStatus.Processing, 59, false)]
    [InlineData(AiAssessmentStatus.Processing, 60, true)]
    public void 能不能重新初判_看狀態與處理中多久(AiAssessmentStatus status, int secondsSinceRequested, bool expected)
    {
        var result = DefectImage.CanReassessAt(status: status, requestedAtUtc: Now, nowUtc: Now.AddSeconds(secondsSinceRequested));

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(AiAssessmentStatus.Queued, 0, true)]
    [InlineData(AiAssessmentStatus.Processing, 59, false)]
    [InlineData(AiAssessmentStatus.Processing, 60, true)]
    [InlineData(AiAssessmentStatus.Failed, 3600, false)]
    [InlineData(AiAssessmentStatus.NotConfigured, 3600, false)]
    [InlineData(AiAssessmentStatus.Succeeded, 3600, false)]
    public void worker能不能取走_排隊中或處理中卡太久(AiAssessmentStatus status, int secondsSinceRequested, bool expected)
    {
        var result = DefectImage.CanStartProcessingAt(status: status, requestedAtUtc: Now, nowUtc: Now.AddSeconds(secondsSinceRequested));

        Assert.Equal(expected, result);
    }

    [Fact]
    public void 一直在中途中斷_接手到上限就記成失敗_不再呼叫模型_人重新排隊後重新計次()
    {
        var image = NewImage();
        var now = Now;
        foreach (var _ in Enumerable.Range(0, DefectImage.MaxProcessingAttempts))
        {
            Assert.True(image.BeginProcessing(now));
            now += DefectImage.StaleAfter;
        }

        var gaveUp = image.BeginProcessing(now);

        Assert.False(gaveUp);
        Assert.Equal((AiAssessmentStatus.Failed, DefectImage.MaxProcessingAttempts), (image.AiStatus, image.AiAttempts));
        Assert.Contains("中途中斷", image.AiError);

        image.BeginReassessment(now.AddSeconds(1));
        Assert.Equal(0, image.AiAttempts);
        Assert.True(image.BeginProcessing(now.AddSeconds(2)));
    }

    [Fact]
    public void 處理中卻沒有開始時間的舊資料_當成卡住_可以接手()
    {
        Assert.True(DefectImage.CanStartProcessingAt(status: AiAssessmentStatus.Processing, requestedAtUtc: null, nowUtc: Now));
    }

    [Fact]
    public void 沒設定模型_排隊中直接記成沒設定_之後可以重新排隊()
    {
        var image = NewImage();

        image.RecordNotConfigured();
        Assert.Equal(AiAssessmentStatus.NotConfigured, image.AiStatus);
        Assert.Throws<InvalidOperationException>(() => image.RecordNotConfigured());

        image.BeginReassessment(Now.AddSeconds(1));
        Assert.Equal(AiAssessmentStatus.Queued, image.AiStatus);
    }

    [Fact]
    public void 失敗後可以馬上重新排隊_錯誤訊息過長時截斷()
    {
        var image = NewImage();
        image.BeginProcessing(Now);

        image.RecordFailure(error: new string('錯', 600), assessedAtUtc: Now);
        Assert.Equal(AiAssessmentStatus.Failed, image.AiStatus);
        Assert.Equal(DefectImage.MaxErrorLength, image.AiError!.Length);
        // 不在處理中時，結果不能直接寫進去：一定要先排隊、被 worker 取走
        Assert.Throws<InvalidOperationException>(() => image.RecordSuggestion(suggestion: Suggestion(), model: "m", assessedAtUtc: Now));

        image.BeginReassessment(Now.AddSeconds(1));
        Assert.Null(image.AiError);
        image.BeginProcessing(Now.AddSeconds(2));
        image.RecordSuggestion(suggestion: Suggestion(), model: "gemini-test", assessedAtUtc: Now.AddSeconds(3));
        Assert.Equal(AiAssessmentStatus.Succeeded, image.AiStatus);
    }
}
