using System.Security.Cryptography;

namespace AoiTracker.Domain.Images;

/// <summary>
/// 通過驗證的瑕疵影像內容。只能用 <see cref="Create"/> 建立，拿到這個型別就代表格式、大小與長寬都檢查過了。
/// </summary>
public sealed class ImageFile
{
    public const long MaxBytes = 5 * 1024 * 1024;

    // 長寬上限。5 MB 的 PNG 解壓縮後可以是幾億像素（一大片同色壓得很小），
    // 不擋的話，瀏覽器或視覺模型解碼時會吃掉幾 GB 記憶體。AOI 的瑕疵局部圖遠小於這個
    public const int MaxDimension = 10_000;
    public const long MaxPixels = 50_000_000;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];

    // 只收視覺模型也吃得下的格式；BMP、TIFF 之類要機台端先轉檔
    private static readonly (byte[] Signature, string ContentType, string Extension, Func<byte[], (long Width, long Height)> ReadSize)[] Formats =
    [
        (PngSignature, "image/png", ".png", PngSize),
        (JpegSignature, "image/jpeg", ".jpg", JpegSize),
    ];

    public ReadOnlyMemory<byte> Content { get; }
    public string ContentType { get; }
    public string Extension { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>內容的 SHA-256（小寫十六進位）。用來擋同一片面板重複上傳同一張圖，也能事後核對檔案有沒有被換掉。</summary>
    public string Sha256 { get; }
    public long SizeBytes => Content.Length;

    private ImageFile(byte[] content, string contentType, string extension, int width, int height)
    {
        Content = content;
        ContentType = contentType;
        Extension = extension;
        Width = width;
        Height = height;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
    }

    /// <summary>
    /// 依檔案開頭的簽章判斷格式，不看使用者給的檔名或 Content-Type：那兩個都可以亂填，
    /// 例如把 HTML 改名成 .png，之後被瀏覽器當網頁執行。長寬從檔頭讀（PNG 的 IHDR、JPEG 的 SOF），不解碼整張圖。
    /// </summary>
    public static ImageFile Create(ReadOnlySpan<byte> content)
    {
        if (content.IsEmpty) throw new DomainException("影像檔是空的");
        if (content.Length > MaxBytes) throw new DomainException($"影像檔不可超過 {MaxBytes / 1024 / 1024} MB");

        // 先複製一份再檢查：呼叫端之後改動或重用原本的緩衝區，不會影響已驗證的內容
        var bytes = content.ToArray();
        var format = Formats.FirstOrDefault(f => bytes.AsSpan().StartsWith(f.Signature));
        if (format.Signature is null)
            throw new DomainException("只接受 PNG 或 JPEG 影像");

        var size = format.ReadSize(bytes);
        if (size.Width <= 0 || size.Height <= 0)
            throw new DomainException("讀不到影像的長寬，檔案可能已損壞");
        if (size.Width > MaxDimension || size.Height > MaxDimension || size.Width * size.Height > MaxPixels)
            throw new DomainException($"影像太大：{size.Width}×{size.Height}，長寬上限 {MaxDimension}、總像素上限 {MaxPixels / 1_000_000} 百萬");

        return new ImageFile(content: bytes, contentType: format.ContentType, extension: format.Extension, width: (int)size.Width, height: (int)size.Height);
    }

    // PNG：簽章（8）之後第一個 chunk 必須是 IHDR，內容開頭是寬、高（各 4 bytes，big-endian）
    private static (long Width, long Height) PngSize(byte[] bytes)
    {
        if (bytes.Length < 24 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return (0, 0);
        return (BigEndian(bytes, offset: 16, length: 4), BigEndian(bytes, offset: 20, length: 4));
    }

    // JPEG：從 SOI 之後一段一段跳（FF 標記 + 2 bytes 長度），遇到 SOFn 就讀高、寬（各 2 bytes）
    private static (long Width, long Height) JpegSize(byte[] bytes)
    {
        var offset = 2;
        while (offset + 4 <= bytes.Length && bytes[offset] == 0xFF)
        {
            var marker = bytes[offset + 1];
            // 沒有長度欄位的標記：填充用的 FF、RSTn、TEM
            if (marker is 0xFF or 0x01 or (>= 0xD0 and <= 0xD7)) { offset += marker == 0xFF ? 1 : 2; continue; }
            // 影像資料開始了卻還沒看到 SOF，不是合法的 JPEG
            if (marker == 0xDA) return (0, 0);
            var segmentLength = (int)BigEndian(bytes, offset: offset + 2, length: 2);
            // C4（DHT）、C8（保留）、CC（DAC）也落在 C0～CF，但不是 SOF
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return offset + 9 <= bytes.Length
                    ? (BigEndian(bytes, offset: offset + 7, length: 2), BigEndian(bytes, offset: offset + 5, length: 2))
                    : (0, 0);
            if (segmentLength < 2) return (0, 0);
            offset += 2 + segmentLength;
        }
        return (0, 0);
    }

    private static long BigEndian(byte[] bytes, int offset, int length) =>
        bytes.AsSpan(offset, length).ToArray().Aggregate(0L, (value, b) => (value << 8) | b);
}
