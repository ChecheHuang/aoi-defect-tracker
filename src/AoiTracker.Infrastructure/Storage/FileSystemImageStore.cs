using System.Text.RegularExpressions;

namespace AoiTracker.Infrastructure.Storage;

public sealed partial class FileSystemImageStore : IImageStore
{
    private readonly string _root;

    public FileSystemImageStore(string rootPath)
    {
        // 結尾補上分隔符號，下面的「在根目錄底下」檢查才不會把 /data/images-other 也當成 /data/images 底下
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)) + Path.DirectorySeparatorChar;
    }

    // 鍵由系統產生（見 DefectImage.StorageKeyFor），格式固定；不符合就拒絕，而不是試著清理
    [GeneratedRegex(@"^\d{4}/\d{2}/[0-9a-f]{32}\.(png|jpg)$")]
    private static partial Regex KeyPattern();

    public async Task SaveAsync(string key, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // 先寫到暫存檔再改名：寫到一半當掉時，不會留下一個名字正確、內容卻不完整的檔案
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
                await stream.WriteAsync(content, ct);
            // 不覆蓋：鍵含隨機 GUID，撞名代表程式有錯，應該讓它失敗而不是蓋掉別人的檔案
            File.Move(temp, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public Task<byte[]> ReadAsync(string key, CancellationToken ct) => File.ReadAllBytesAsync(PathFor(key), ct);

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        File.Delete(PathFor(key));
        return Task.CompletedTask;
    }

    private string PathFor(string key)
    {
        if (!KeyPattern().IsMatch(key))
            throw new ArgumentException($"不合法的影像儲存鍵：{key}", nameof(key));
        var path = Path.GetFullPath(Path.Combine(_root, key));
        // 格式檢查已經擋掉 ..，這裡再確認一次真的落在根目錄底下（縱深防禦）
        if (!path.StartsWith(_root, StringComparison.Ordinal))
            throw new ArgumentException($"影像儲存鍵超出根目錄：{key}", nameof(key));
        return path;
    }
}
