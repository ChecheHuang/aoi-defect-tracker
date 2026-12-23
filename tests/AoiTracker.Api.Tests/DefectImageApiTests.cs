using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AoiTracker.Api.Images;
using AoiTracker.Infrastructure.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AoiTracker.Api.Tests;

[Collection(ApiCollection.Name)]
public sealed class DefectImageApiTests(ApiFixture fixture) : IAsyncLifetime
{
    private static readonly byte[] PngHeader =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        // IHDR：長度 13、型別、寬 64、高 48、其餘欄位（CRC 不檢查）
        0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 64, 0, 0, 0, 48, 8, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private HttpClient Qa { get; set; } = null!;

    public async Task InitializeAsync()
    {
        Qa = await fixture.ClientAsAsync("qa");
        // 預設回「疑似誤判」；要別的回應的測試自己改
        fixture.Gemini.Reset(() => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.9));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // 只要有 PNG 簽章與 IHDR 就能通過驗證（不解碼）；後面放不同內容，雜湊值才不會相同
    private static byte[] Png(string marker) => [.. PngHeader, .. Encoding.UTF8.GetBytes(marker)];

    // SOI + SOF0（高 48、寬 64）+ EOI
    private static readonly byte[] Jpeg =
        [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 48, 0x00, 64, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01, 0xFF, 0xD9];

    private static MultipartFormDataContent ImageForm(byte[] content, string fileName = "defect.png") =>
        new() { { new ByteArrayContent(content), "file", fileName } };

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<long> ImportPanel(string date, string serial, string verdict = "NG,Scratch")
    {
        var csv = $"machine_code,panel_serial,inspected_at,verdict,defect_type\nAOI-01,{serial},{date}T09:00:00,{verdict}\n";
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "i.csv" } };
        (await Qa.PostAsync("/api/batches", form)).EnsureSuccessStatusCode();
        var page = await ReadJson(await Qa.GetAsync($"/api/results?from={date}&to={date}"));
        return page.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("panelSerial").GetString() == serial)
            .GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> Upload(long resultId, byte[] content, HttpClient? client = null)
    {
        var response = await (client ?? Qa).PostAsync($"/api/results/{resultId}/images", ImageForm(content));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadJson(response);
    }

    private async Task<string?> ReviewStatusOf(string date, long id)
    {
        var page = await ReadJson(await Qa.GetAsync($"/api/results?from={date}&to={date}"));
        return page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == id).GetProperty("reviewStatus").GetString();
    }

    [Fact]
    public async Task 上傳影像後拿到AI建議_但複判狀態不變()
    {
        var id = await ImportPanel(date: "2026-10-01", serial: "P-IMG-1");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.82, reason: "細長亮線");
        var before = fixture.Gemini.Received.Count;

        var image = await Upload(id, Png("img-1"));

        var ai = image.GetProperty("ai");
        Assert.Equal("Succeeded", ai.GetProperty("status").GetString());
        Assert.Equal("ConfirmedDefect", ai.GetProperty("verdict").GetString());
        Assert.Equal("Scratch", ai.GetProperty("defectType").GetString());
        Assert.Equal(0.82, ai.GetProperty("confidence").GetDouble());
        Assert.Equal("細長亮線", ai.GetProperty("reason").GetString());
        Assert.Equal("image/png", image.GetProperty("contentType").GetString());
        Assert.Equal("qa", image.GetProperty("uploadedBy").GetString());
        Assert.Equal("品管一", image.GetProperty("uploadedByName").GetString());
        // AI 只給建議：面板仍是待複判，要等人判
        Assert.Equal("Pending", await ReviewStatusOf(date: "2026-10-01", id: id));

        var request = fixture.Gemini.Received.Skip(before).Single();
        // 金鑰放在 header，不出現在網址
        Assert.Equal(ApiFixture.GeminiTestKey, request.ApiKey);
        Assert.DoesNotContain("key=", request.Uri.Query);
        Assert.EndsWith(":generateContent", request.Uri.AbsolutePath);
        var inline = JsonDocument.Parse(request.Body).RootElement.GetProperty("contents")[0].GetProperty("parts")[1].GetProperty("inlineData");
        Assert.Equal("image/png", inline.GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(Png("img-1")), inline.GetProperty("data").GetString());
    }

    [Fact]
    public async Task 檢視者可以看影像清單與影像檔_不能上傳也不能重試()
    {
        var id = await ImportPanel(date: "2026-10-02", serial: "P-IMG-2");
        var image = await Upload(id, Png("img-2"));
        var viewer = await fixture.ClientAsAsync("viewer");

        var list = await ReadJson(await viewer.GetAsync($"/api/results/{id}/images"));
        var content = await viewer.GetAsync($"/api/images/{image.GetProperty("id").GetInt64()}/content");
        var upload = await viewer.PostAsync($"/api/results/{id}/images", ImageForm(Png("img-2b")));
        var retry = await viewer.PostAsync($"/api/images/{image.GetProperty("id").GetInt64()}/assessment", null);

        Assert.Single(list.EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal("image/png", content.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", content.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(Png("img-2"), await content.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Forbidden, upload.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
    }

    [Fact]
    public async Task 影像檔存在設定的資料夾_檔名由系統產生不用上傳時的檔名()
    {
        var id = await ImportPanel(date: "2026-10-03", serial: "P-IMG-3");

        var response = await Qa.PostAsync($"/api/results/{id}/images", ImageForm(Png("img-3"), fileName: "../../evil.png"));
        var image = await ReadJson(response);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var files = Directory.GetFiles(fixture.ImageRoot, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(files, f => f.Contains("evil"));
        Assert.Contains(files, f => File.ReadAllBytes(f).SequenceEqual(Png("img-3")));
        Assert.Matches("^[0-9a-f]{64}$", image.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task 不是影像_面板不是NG_重複上傳_檔案太大_回400()
    {
        var ng = await ImportPanel(date: "2026-10-04", serial: "P-IMG-4");
        var ok = await ImportPanel(date: "2026-10-04", serial: "P-IMG-4-OK", verdict: "OK,");
        await Upload(ng, Png("img-4"));

        var html = await Qa.PostAsync($"/api/results/{ng}/images", ImageForm(Encoding.UTF8.GetBytes("<html><script>alert(1)</script>"), fileName: "x.png"));
        var okPanel = await Qa.PostAsync($"/api/results/{ok}/images", ImageForm(Png("img-4-ok")));
        var duplicate = await Qa.PostAsync($"/api/results/{ng}/images", ImageForm(Png("img-4")));
        var tooBig = await Qa.PostAsync($"/api/results/{ng}/images", ImageForm([.. PngHeader, .. new byte[5 * 1024 * 1024]]));
        var empty = await Qa.PostAsync($"/api/results/{ng}/images", ImageForm([]));
        var missing = await Qa.PostAsync("/api/results/999999999/images", ImageForm(Png("img-4-missing")));

        Assert.Equal(HttpStatusCode.BadRequest, html.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, okPanel.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Contains("已經上傳過", (await ReadJson(duplicate)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, tooBig.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Single((await ReadJson(await Qa.GetAsync($"/api/results/{ng}/images"))).EnumerateArray());
    }

    [Fact]
    public async Task 模型呼叫失敗_影像照樣存好_記錄失敗原因_可以重試()
    {
        var id = await ImportPanel(date: "2026-10-05", serial: "P-IMG-5");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"overloaded"}}""");

        var failed = await Upload(id, Png("img-5"));
        var imageId = failed.GetProperty("id").GetInt64();

        Assert.Equal("Failed", failed.GetProperty("ai").GetProperty("status").GetString());
        var error = failed.GetProperty("ai").GetProperty("error").GetString();
        Assert.Contains("503", error);
        // 服務端的錯誤原文（可能有專案資訊）只留在 log，不給檢視者看
        Assert.DoesNotContain("overloaded", error);

        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Particle", confidence: 0.7);
        var retried = await ReadJson(await Qa.PostAsync($"/api/images/{imageId}/assessment", null));
        var again = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);

        Assert.Equal("Succeeded", retried.GetProperty("ai").GetProperty("status").GetString());
        Assert.Equal("Particle", retried.GetProperty("ai").GetProperty("defectType").GetString());
        // 已經有建議的不重跑：同一張圖的建議固定下來，一致率才有意義
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task 模型回傳的內容不合格式_記成失敗而不是500()
    {
        var id = await ImportPanel(date: "2026-10-06", serial: "P-IMG-6");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Envelope("我覺得是刮傷");

        var image = await Upload(id, Png("img-6"));

        Assert.Equal("Failed", image.GetProperty("ai").GetProperty("status").GetString());
        Assert.Contains("格式不正確", image.GetProperty("ai").GetProperty("error").GetString());
    }

    [Fact]
    public async Task 模型沒有回傳結果_例如被安全機制擋下_記成失敗()
    {
        var id = await ImportPanel(date: "2026-10-09", serial: "P-IMG-9");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.OK, """{"candidates":[],"promptFeedback":{"blockReason":"SAFETY"}}""");

        var image = await Upload(id, Png("img-9"));

        Assert.Equal("Failed", image.GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public async Task 回應裡的思考片段不當成答案()
    {
        var id = await ImportPanel(date: "2026-10-10", serial: "P-IMG-10");
        var answer = """{"verdict":"ConfirmedDefect","defectType":"Mura","confidence":0.6,"reason":"大面積亮度不均"}""";
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            candidates = new[] { new { content = new { parts = new object[] { new { text = "先看左上角…", thought = true }, new { text = answer } } } } },
        }));

        var image = await Upload(id, Png("img-10"));

        Assert.Equal("Succeeded", image.GetProperty("ai").GetProperty("status").GetString());
        Assert.Equal("Mura", image.GetProperty("ai").GetProperty("defectType").GetString());
    }

    [Fact]
    public async Task 呼叫模型逾時_記成失敗並說明是逾時()
    {
        var id = await ImportPanel(date: "2026-10-11", serial: "P-IMG-11");
        fixture.Gemini.Respond = () => throw new TaskCanceledException("模擬 HttpClient 逾時", new TimeoutException());

        var image = await Upload(id, Png("img-11"));

        Assert.Equal("Failed", image.GetProperty("ai").GetProperty("status").GetString());
        Assert.Contains("逾時", image.GetProperty("ai").GetProperty("error").GetString());
    }

    [Fact]
    public async Task JPEG可以上傳_回傳的內容類型依檔案簽章判斷()
    {
        var id = await ImportPanel(date: "2026-10-12", serial: "P-IMG-12");

        var response = await Qa.PostAsync($"/api/results/{id}/images", ImageForm(Jpeg, fileName: "photo.png"));
        var image = await ReadJson(response);
        var content = await Qa.GetAsync($"/api/images/{image.GetProperty("id").GetInt64()}/content");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("image/jpeg", image.GetProperty("contentType").GetString());
        Assert.Equal("image/jpeg", content.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task 兩人同時上傳同一張圖_只存一張_另一個回400()
    {
        var id = await ImportPanel(date: "2026-10-13", serial: "P-IMG-13");
        var otherQa = await fixture.ClientAsAsync("qa2");

        var responses = await Task.WhenAll(
            Qa.PostAsync($"/api/results/{id}/images", ImageForm(Png("img-13"))),
            otherQa.PostAsync($"/api/results/{id}/images", ImageForm(Png("img-13"))));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], responses.Select(r => r.StatusCode).OrderBy(s => s == HttpStatusCode.BadRequest));
        Assert.Single((await ReadJson(await Qa.GetAsync($"/api/results/{id}/images"))).EnumerateArray());
        // 沒寫進資料庫的那份檔案也要清掉
        Assert.Single(Directory.GetFiles(fixture.ImageRoot, "*", SearchOption.AllDirectories), f => File.ReadAllBytes(f).SequenceEqual(Png("img-13")));
    }

    [Fact]
    public async Task 上傳還在等模型時按重新初判_回409_不會兩次互蓋()
    {
        var id = await ImportPanel(date: "2026-10-14", serial: "P-IMG-14");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.9);
        fixture.Gemini.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var uploading = Qa.PostAsync($"/api/results/{id}/images", ImageForm(Png("img-14")));
        await fixture.Gemini.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var imageId = (await ReadJson(await Qa.GetAsync($"/api/results/{id}/images"))).EnumerateArray().Single().GetProperty("id").GetInt64();
        var meanwhile = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);
        fixture.Gemini.Hold.SetResult();
        var uploaded = await uploading;

        Assert.Equal(HttpStatusCode.Conflict, meanwhile.StatusCode);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        Assert.Equal("Succeeded", (await ReadJson(uploaded)).GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public async Task 兩人同時按重新初判_只有一個去問模型()
    {
        var id = await ImportPanel(date: "2026-10-15", serial: "P-IMG-15");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
        var imageId = (await Upload(id, Png("img-15"))).GetProperty("id").GetInt64();
        var otherQa = await fixture.ClientAsAsync("qa2");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.7);
        var before = fixture.Gemini.Received.Count;

        var responses = await Task.WhenAll(
            Qa.PostAsync($"/api/images/{imageId}/assessment", null),
            otherQa.PostAsync($"/api/images/{imageId}/assessment", null));

        // 後到的那個：還在處理中（409），或前一個已經成功（400：已經有建議）
        var statuses = responses.Select(r => r.StatusCode).ToList();
        Assert.Single(statuses, HttpStatusCode.OK);
        Assert.Single(statuses, s => s is HttpStatusCode.Conflict or HttpStatusCode.BadRequest);
        Assert.Equal(before + 1, fixture.Gemini.Received.Count);
    }

    [Fact]
    public async Task 重新初判時影像檔不見了_回404()
    {
        var id = await ImportPanel(date: "2026-10-16", serial: "P-IMG-16");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
        var imageId = (await Upload(id, Png("img-16"))).GetProperty("id").GetInt64();
        File.Delete(Directory.GetFiles(fixture.ImageRoot, "*", SearchOption.AllDirectories).Single(f => File.ReadAllBytes(f).SequenceEqual(Png("img-16"))));

        var response = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task 沒設定金鑰_影像照常上傳與檢視_只是沒有AI建議()
    {
        await using var withoutKey = fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.Configure<GeminiOptions>(o => o.ApiKey = "")));
        var qa = await fixture.ClientAsAsync("qa", withoutKey);
        var id = await ImportPanel(date: "2026-10-07", serial: "P-IMG-7");
        var before = fixture.Gemini.Received.Count;

        var image = await Upload(id, Png("img-7"), client: qa);
        var content = await qa.GetAsync($"/api/images/{image.GetProperty("id").GetInt64()}/content");

        Assert.Equal("NotConfigured", image.GetProperty("ai").GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal(before, fixture.Gemini.Received.Count);
    }

    [Fact]
    public async Task AI一致率_只算已複判的面板_以人最後的判定為準()
    {
        const string Date = "2026-10-08";
        var agreed = await ImportPanel(date: Date, serial: "P-AGR-1");
        var disagreed = await ImportPanel(date: Date, serial: "P-AGR-2");
        var pending = await ImportPanel(date: Date, serial: "P-AGR-3");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.8);
        foreach (var id in new[] { agreed, disagreed, pending }) await Upload(id, Png($"agr-{id}"));

        await Qa.PatchAsJsonAsync($"/api/results/{agreed}/review", new { status = "ConfirmedDefect", seenStatus = "Pending" });
        await Qa.PatchAsJsonAsync($"/api/results/{disagreed}/review", new { status = "FalseCall", seenStatus = "Pending" });
        var summary = await ReadJson(await Qa.GetAsync($"/api/reports/ai-agreement?from={Date}&to={Date}"));

        Assert.Equal(2, summary.GetProperty("compared").GetInt32());
        Assert.Equal(1, summary.GetProperty("agreed").GetInt32());
        Assert.Equal(0.5, summary.GetProperty("agreementRate").GetDouble());
        Assert.Equal(1, summary.GetProperty("aiDefectHumanFalseCall").GetInt32());
    }
}

public sealed class FileSystemImageStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"aoi-store-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task 存進去讀得回來_刪掉後讀不到()
    {
        var store = new FileSystemImageStore(_root);
        const string Key = "2026/12/0f8fad5bd9cb469fa16570867728950e.png";

        await store.SaveAsync(Key, new byte[] { 1, 2, 3 }, CancellationToken.None);
        var read = await store.ReadAsync(Key, CancellationToken.None);
        await store.DeleteAsync(Key, CancellationToken.None);

        Assert.Equal([1, 2, 3], read);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ReadAsync(Key, CancellationToken.None));
    }

    [Theory]
    [InlineData("../0f8fad5bd9cb469fa16570867728950e.png")]
    [InlineData("2026/12/../../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("2026/12/0F8FAD5BD9CB469FA16570867728950E.png")]
    [InlineData("2026/12/0f8fad5bd9cb469fa16570867728950e.html")]
    [InlineData("2026/12/evil.png")]
    public async Task 不是系統產生格式的鍵_一律拒絕(string key)
    {
        var store = new FileSystemImageStore(_root);

        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(key, new byte[] { 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(key, CancellationToken.None));
    }
}
