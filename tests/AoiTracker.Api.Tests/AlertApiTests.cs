using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AoiTracker.Api.Alerts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace AoiTracker.Api.Tests;

/// <summary>取代送往 webhook 的 HTTP：記下收到的內容，回傳測試指定的狀態碼。</summary>
public sealed class FakeWebhookHandler : HttpMessageHandler
{
    private readonly List<string> _bodies = [];
    private readonly List<long?> _contentLengths = [];

    /// <summary>每個請求宣告的 Content-Length（null 代表沒帶，用 chunked 送）。</summary>
    public IReadOnlyList<long?> ContentLengths
    {
        get { lock (_bodies) return [.. _contentLengths]; }
    }

    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    public IReadOnlyList<string> Bodies
    {
        get { lock (_bodies) return [.. _bodies]; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var length = request.Content!.Headers.ContentLength;
        var body = await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_bodies)
        {
            _bodies.Add(body);
            _contentLengths.Add(length);
        }
        return new HttpResponseMessage(Status);
    }

    protected override void Dispose(bool disposing) { }
}

/// <summary>收集所有 log，用來確認敏感資訊（webhook 網址）沒有被寫出去。</summary>
public sealed class CollectingLoggerProvider : ILoggerProvider
{
    private readonly List<string> _messages = [];

    public IReadOnlyList<string> Messages
    {
        get { lock (_messages) return [.. _messages]; }
    }

    public ILogger CreateLogger(string categoryName) => new Collector(this, categoryName);

    public void Dispose() { }

    private sealed class Collector(CollectingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._messages) owner._messages.Add($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}

/// <summary>
/// 良率告警：每個測試一個設了 webhook 的 host（門檻調小，測試資料才不用上百片），webhook 換成假的 handler。
/// 時鐘可以快轉，重試不用真的等 30 秒。
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class AlertApiTests(ApiFixture fixture) : IAsyncLifetime
{
    private const string Header = "machine_code,panel_serial,inspected_at,verdict,defect_type\n";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private readonly FakeWebhookHandler _webhook = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly CollectingLoggerProvider _logs = new();
    private const string WebhookUrl = "http://webhook.test/hooks/T000/B000/secret-token";
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient Qa { get; set; } = null!;

    public async Task InitializeAsync()
    {
        _factory = fixture.Factory.WithWebHostBuilder(host => host
            // 這個 provider 收所有等級（不受 appsettings 的等級設定影響），確認 HttpClient 的請求 log 真的拿掉了
            .ConfigureLogging(logging => logging.AddProvider(_logs).AddFilter<CollectingLoggerProvider>(category: null, level: LogLevel.Trace))
            .ConfigureTestServices(services =>
        {
            services.Configure<AlertOptions>(o =>
            {
                o.WebhookUrl = WebhookUrl;
                o.MinActualYield = 0.92;
                o.MinPanels = 5;
                o.FalseCallRateIncrease = 0.3;
                o.MinReviewed = 2;
                o.BaselineDays = 7;
            });
            services.AddSingleton<TimeProvider>(_clock);
            services.AddHttpClient<WebhookSender>().ConfigurePrimaryHttpMessageHandler(() => _webhook);
            ApiFixture.RemoveBackgroundWorkers(services);
        }));
        Qa = await fixture.ClientAsAsync("qa", _factory);
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    // okCount 片 OK、ngCount 片 NG，序號帶日期與 tag，不同測試不會撞
    private static string Csv(string date, string machine, string tag, int okCount, int ngCount) =>
        Header + string.Concat(Enumerable.Range(0, okCount + ngCount).Select(i =>
            $"{machine},P-ALR-{tag}-{i},{date}T10:{i / 60:00}:{i % 60:00},{(i < okCount ? "OK," : "NG,Scratch")}\n"));

    private static async Task<HttpResponseMessage> Import(HttpClient client, string csv)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "alert.csv" } };
        return await client.PostAsync("/api/batches", form);
    }

    private async Task<JsonElement[]> AlertsOn(string date, HttpClient? client = null) =>
        (await (client ?? Qa).GetFromJsonAsync<JsonElement>("/api/alerts?limit=100")).GetProperty("items").EnumerateArray()
            .Where(a => a.GetProperty("taiwanDate").GetString() == date).ToArray();

    private string[] WebhookTexts(string contains) =>
        _webhook.Bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("text").GetString()!).Where(t => t.Contains(contains)).ToArray();

    private static async Task<T> WaitUntil<T>(Func<Task<T?>> probe, string what) where T : class
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (await probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException($"等了 {WaitLimit.TotalSeconds} 秒：{what}");
    }

    private async Task<long[]> ResultIds(string date) =>
        (await Qa.GetFromJsonAsync<JsonElement>($"/api/results?from={date}&to={date}&verdict=Ng")).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetInt64()).ToArray();

    [Fact]
    public async Task 匯入後實際良率低於門檻_webhook收到text格式的通知_紀錄標成已送出()
    {
        const string Date = "2026-08-01";

        var import = await Import(Qa, Csv(date: Date, machine: "AOI-03", tag: "LOW", okCount: 8, ngCount: 2));
        var texts = await WaitUntil(() => Task.FromResult(WebhookTexts(Date) is { Length: > 0 } t ? t : null), "webhook 收到通知");
        var alert = await WaitUntil(async () => (await AlertsOn(Date)).FirstOrDefault(a => a.GetProperty("deliveryStatus").GetString() == "Delivered") is { ValueKind: JsonValueKind.Object } a ? (object)a : null, "告警標成已送出");

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal("【良率告警】AOI-03 2026-08-01 實際良率 80.00%（10 片，待複判 2 片暫算不良），低於門檻 92.00%", Assert.Single(texts));
        // 要帶 Content-Length：只看這個標頭的接收端，收到 chunked 的請求會讀到空內容
        Assert.All(_webhook.ContentLengths, length => Assert.NotNull(length));
        // webhook 網址就是密鑰（Slack 的在路徑裡），不能出現在任何 log
        Assert.DoesNotContain(_logs.Messages, m => m.Contains("secret-token"));
        Assert.Contains(_logs.Messages, m => m.Contains("良率告警") || m.Contains("YieldAlert"));
        var delivered = (JsonElement)alert;
        Assert.Equal(("LowActualYield", 1), (delivered.GetProperty("rule").GetString(), delivered.GetProperty("attempts").GetInt32()));
    }

    [Fact]
    public async Task 同一天再匯入_還是低於門檻_同一事件不重複通知()
    {
        const string Date = "2026-08-02";
        await Import(Qa, Csv(date: Date, machine: "AOI-03", tag: "DUP-A", okCount: 8, ngCount: 2));
        await WaitUntil(() => Task.FromResult(WebhookTexts(Date) is { Length: > 0 } t ? t : null), "第一次通知");

        await Import(Qa, Csv(date: Date, machine: "AOI-03", tag: "DUP-B", okCount: 1, ngCount: 3));
        // 給 worker 時間：要是寫了第二筆，訊號會馬上叫醒它送出
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.Single(await AlertsOn(Date));
        Assert.Single(WebhookTexts(Date));
    }

    [Fact]
    public async Task webhook失敗_匯入照常成功_記下原因_時間到了重試成功()
    {
        const string Date = "2026-08-03";
        _webhook.Status = HttpStatusCode.InternalServerError;

        var import = await Import(Qa, Csv(date: Date, machine: "AOI-01", tag: "FAIL", okCount: 5, ngCount: 5));
        var failed = await WaitUntil(async () => (await AlertsOn(Date)).FirstOrDefault(a => a.GetProperty("attempts").GetInt32() == 1 && a.GetProperty("lastError").ValueKind == JsonValueKind.String) is { ValueKind: JsonValueKind.Object } a ? (object)a : null, "第一次失敗被記下");

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        var first = (JsonElement)failed;
        Assert.Equal(("Pending", "webhook 回應 HTTP 500"), (first.GetProperty("deliveryStatus").GetString(), first.GetProperty("lastError").GetString()));

        // 30 秒後重試；這次對方好了
        _webhook.Status = HttpStatusCode.OK;
        _clock.Advance(TimeSpan.FromSeconds(31));
        _factory.Services.GetRequiredService<AlertSignal>().Notify();
        var retried = await WaitUntil(async () => (await AlertsOn(Date)).FirstOrDefault(a => a.GetProperty("deliveryStatus").GetString() == "Delivered") is { ValueKind: JsonValueKind.Object } a ? (object)a : null, "重試後送出");

        Assert.Equal(2, ((JsonElement)retried).GetProperty("attempts").GetInt32());
        Assert.Equal(2, WebhookTexts(Date).Length);
    }

    [Fact]
    public async Task webhook回4xx_直接放棄_時間到了也不重試()
    {
        const string Date = "2026-08-04";
        _webhook.Status = HttpStatusCode.NotFound;

        await Import(Qa, Csv(date: Date, machine: "AOI-01", tag: "GONE", okCount: 5, ngCount: 5));
        var rejected = await WaitUntil(async () => (await AlertsOn(Date)).FirstOrDefault(a => a.GetProperty("deliveryStatus").GetString() == "Failed") is { ValueKind: JsonValueKind.Object } a ? (object)a : null, "拒收後放棄");

        var first = (JsonElement)rejected;
        Assert.Equal((1, "webhook 回應 HTTP 404"), (first.GetProperty("attempts").GetInt32(), first.GetProperty("lastError").GetString()));

        // 對方好了、時間也過了，已放棄的不會再送
        _webhook.Status = HttpStatusCode.OK;
        _clock.Advance(TimeSpan.FromMinutes(11));
        _factory.Services.GetRequiredService<AlertSignal>().Notify();
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.Equal(1, (await AlertsOn(Date)).Single().GetProperty("attempts").GetInt32());
        Assert.Single(WebhookTexts(Date));
    }

    [Fact]
    public async Task 複判後誤判率比前幾天突然升高_告警()
    {
        const string Baseline = "2026-08-09";
        const string Date = "2026-08-10";
        await Import(Qa, Csv(date: Baseline, machine: "AOI-02", tag: "BASE", okCount: 8, ngCount: 2));
        await Import(Qa, Csv(date: Date, machine: "AOI-02", tag: "SPIKE", okCount: 8, ngCount: 2));
        foreach (var id in await ResultIds(Baseline))
            await Qa.PatchAsJsonAsync($"/api/results/{id}/review", new { status = "ConfirmedDefect", seenStatus = "Pending" });

        foreach (var id in await ResultIds(Date))
            (await Qa.PatchAsJsonAsync($"/api/results/{id}/review", new { status = "FalseCall", seenStatus = "Pending" })).EnsureSuccessStatusCode();
        var texts = await WaitUntil(() => Task.FromResult(WebhookTexts($"【誤判率告警】AOI-02 {Date}") is { Length: > 0 } t ? t : null), "誤判率告警");

        Assert.Contains("誤判率 100.00%（已複判 2 片），前 7 天是 0.00%（2 片）", Assert.Single(texts));
        Assert.Single(await AlertsOn(Date), a => a.GetProperty("rule").GetString() == "FalseCallRateSpike");
    }

    [Fact]
    public async Task 沒設定webhook_不評估也不記錄_其他功能照常()
    {
        const string Date = "2026-08-20";
        var main = await fixture.ClientAsAsync("qa");

        var import = await Import(main, Csv(date: Date, machine: "AOI-03", tag: "OFF", okCount: 100, ngCount: 50));
        var list = await main.GetFromJsonAsync<JsonElement>("/api/alerts");

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.False(list.GetProperty("enabled").GetBoolean());
        Assert.Empty(await AlertsOn(Date, main));
    }
}

/// <summary>拒收的判斷是純函式，不必啟動 API 與資料庫。</summary>
public sealed class WebhookRejectionTests
{
    [Theory]
    [InlineData(400, true)]
    [InlineData(401, true)]
    [InlineData(404, true)]
    [InlineData(408, false)]
    [InlineData(429, false)]
    [InlineData(500, false)]
    [InlineData(503, false)]
    public void 只有4xx算拒收_408與429與5xx會重試(int status, bool permanent) =>
        Assert.Equal(permanent, WebhookSender.IsPermanentRejection((HttpStatusCode)status));
}
