using System.Net.Http.Json;
using System.Text.Json;

namespace AoiTracker.Api.Tests;

/// <summary>AI 初判在背景做：測試要等 worker 把影像處理完（成功、失敗或沒設定），才能檢查結果。</summary>
public static class AiWait
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(100);

    /// <summary>重抓這片面板的影像清單，直到這張不再是排隊中或處理中；回傳那時的影像。</summary>
    public static async Task<JsonElement> UntilDoneAsync(HttpClient client, long resultId, long imageId)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (true)
        {
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/results/{resultId}/images");
            var image = list.EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == imageId);
            var status = image.GetProperty("ai").GetProperty("status").GetString();
            if (status is not ("Queued" or "Processing")) return image;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"影像 {imageId} 等了 {Limit.TotalSeconds} 秒還是 {status}");
            await Task.Delay(PollEvery);
        }
    }
}
