using System.Net;
using System.Text;
using System.Text.Json;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 取代送往 Gemini 的 HTTP：記下收到的請求，回傳測試指定的內容。
/// 同一個 collection 的測試依序執行，所以每個測試設定自己的 <see cref="Respond"/> 不會互相干擾。
/// </summary>
public sealed class FakeGeminiHandler : HttpMessageHandler
{
    public sealed record ReceivedRequest(Uri Uri, string? ApiKey, string Body);

    private readonly List<ReceivedRequest> _received = [];

    public Func<HttpResponseMessage> Respond { get; set; } = () => Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.9);

    private TaskCompletionSource? _hold;

    /// <summary>
    /// 設定之後，下一個進來的請求會先停住，等測試呼叫 SetResult 才回應；用來製造「上傳還在等模型」的時間窗。
    /// 只卡一個請求：之後進來的照常馬上回應。回應內容在進來的那一刻就決定（之後再改 Respond 不影響它）
    /// </summary>
    public TaskCompletionSource? Hold
    {
        get => _hold;
        set => _hold = value;
    }

    /// <summary>有請求停在 <see cref="Hold"/> 時完成。</summary>
    public TaskCompletionSource Arrived { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<ReceivedRequest> Received
    {
        get { lock (_received) return [.. _received]; }
    }

    /// <summary>模擬 Gemini 成功回應：答案是放在 candidates[0].content.parts[0].text 裡的 JSON 字串。</summary>
    public static HttpResponseMessage Suggestion(string verdict, string defectType, double confidence, string reason = "測試用的理由") =>
        Envelope(JsonSerializer.Serialize(new { verdict, defectType, confidence, reason }));

    public static HttpResponseMessage Envelope(string answerText) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
    {
        candidates = new[] { new { content = new { parts = new[] { new { text = answerText } }, role = "model" }, finishReason = "STOP" } },
    }));

    /// <summary>每個測試開始時呼叫，清掉上一個測試留下的等待設定。</summary>
    public void Reset(Func<HttpResponseMessage> respond)
    {
        Respond = respond;
        Hold = null;
        Arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var apiKey = request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null;
        lock (_received) _received.Add(new ReceivedRequest(request.RequestUri!, apiKey, body));
        var response = Respond();
        if (Interlocked.Exchange(ref _hold, null) is { } hold)
        {
            Arrived.TrySetResult();
            await hold.Task;
        }
        return response;
    }

    // IHttpClientFactory 會定期回收並 Dispose handler；這個假物件整個測試期間共用，不讓它被處置
    protected override void Dispose(bool disposing) { }
}
