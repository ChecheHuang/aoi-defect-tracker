using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Alerts;

/// <summary>
/// 把告警 POST 到 incoming webhook，內容是 <c>{"text": "..."}</c>：Slack 直接吃這個格式，
/// Discord 在網址後面加 <c>/slack</c> 也吃；多數聊天工具的 incoming webhook 都相容。
/// </summary>
public sealed class WebhookSender(HttpClient http, IOptions<AlertOptions> options)
{
    // 比 YieldAlert.SendLease 短：逾時一定在租約結束前發生，不會有別人在這次還沒結束時又送一次
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 4xx 代表請求本身被拒（網址錯、權杖失效、格式不收），重送也一樣，不必重試；
    /// 408 逾時與 429 限流是暫時的，跟 5xx、連不上一樣值得再試。
    /// </summary>
    public static bool IsPermanentRejection(HttpStatusCode status) =>
        (int)status is >= 400 and < 500 && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    /// <exception cref="HttpRequestException">連不上或回應不是 2xx。</exception>
    /// <exception cref="TaskCanceledException">逾時。</exception>
    public async Task SendAsync(string text, CancellationToken ct)
    {
        // 先序列化成字串再送，請求帶 Content-Length：PostAsJsonAsync 會用 chunked 串流送出，
        // 簡單的接收端（例如 Python 的 http.server）只看 Content-Length，會讀到空的內容
        using var content = new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(options.Value.WebhookUrl, content, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"webhook 回應 HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }
}
