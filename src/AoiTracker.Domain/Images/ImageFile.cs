using System.Security.Cryptography;

namespace AoiTracker.Domain.Images;

/// <summary>
/// 通過驗證的瑕疵影像內容。只能用 <see cref="Create"/> 建立，拿到這個型別就代表格式與大小都檢查過了。
/// </summary>
public sealed class ImageFile
{
    public const long MaxBytes = 5 * 1024 * 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];

    // 只收視覺模型也吃得下的格式；BMP、TIFF 之類要機台端先轉檔
    private static readonly (byte[] Signature, string ContentType, string Extension)[] Formats =
    [
        (PngSignature, "image/png", ".png"),
        (JpegSignature, "image/jpeg", ".jpg"),
    ];

    public static IReadOnlyList<string> AllowedContentTypes { get; } = Formats.Select(f => f.ContentType).ToList();

    public ReadOnlyMemory<byte> Content { get; }
    public string ContentType { get; }
    public string Extension { get; }
    /// <summary>內容的 SHA-256（小寫十六進位）。用來擋同一片面板重複上傳同一張圖，也能事後核對檔案有沒有被換掉。</summary>
    public string Sha256 { get; }
    public long SizeBytes => Content.Length;

    private ImageFile(byte[] content, string contentType, string extension)
    {
        Content = content;
        ContentType = contentType;
        Extension = extension;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
    }

    /// <summary>
    /// 依檔案開頭的簽章判斷格式，不看使用者給的檔名或 Content-Type：那兩個都可以亂填，
    /// 例如把 HTML 改名成 .png，之後被瀏覽器當網頁執行。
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

        return new ImageFile(bytes, format.ContentType, format.Extension);
    }
}
