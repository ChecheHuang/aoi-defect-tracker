namespace AoiTracker.Infrastructure.Storage;

/// <summary>
/// 瑕疵影像檔的存放處。目前是本機檔案系統（Docker volume）；要換成 S3、Azure Blob 只要換一個實作，
/// 呼叫端只認得「鍵」，不知道檔案實際放在哪裡。
/// </summary>
public interface IImageStore
{
    Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken ct);

    /// <exception cref="FileNotFoundException">鍵不存在。</exception>
    Task<byte[]> ReadAsync(string key, CancellationToken ct);

    /// <summary>鍵不存在時不做事。</summary>
    Task DeleteAsync(string key, CancellationToken ct);
}
