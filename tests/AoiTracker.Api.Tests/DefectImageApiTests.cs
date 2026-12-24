using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AoiTracker.Api.Images;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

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

    // 上傳並等背景 worker 初判完。每個上傳影像的測試都要等完：佇列是共用的，
    // 沒等完的影像會拖到下一個測試才被處理，吃掉下一個測試設定的假回應
    private async Task<JsonElement> Upload(long resultId, byte[] content, HttpClient? client = null)
    {
        var queued = await UploadQueued(resultId, content, client);
        return await AiWait.UntilDoneAsync(client: client ?? Qa, resultId: resultId, imageId: queued.GetProperty("id").GetInt64());
    }

    // 只上傳、不等初判：回傳的是上傳當下的狀態
    private async Task<JsonElement> UploadQueued(long resultId, byte[] content, HttpClient? client = null)
    {
        var response = await (client ?? Qa).PostAsync($"/api/results/{resultId}/images", ImageForm(content));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadJson(response);
    }

    private Task<JsonElement> WaitForAi(long resultId, JsonElement image, HttpClient? client = null) =>
        AiWait.UntilDoneAsync(client: client ?? Qa, resultId: resultId, imageId: image.GetProperty("id").GetInt64());

    // 直接在資料庫建一張影像（含檔案），用來模擬「程序重啟前留下的」佇列狀態；不會叫醒 worker
    private async Task<long> SeedImage(long resultId, string marker, Action<DefectImage> arrange)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AoiDbContext>();
        var file = ImageFile.Create(Png(marker));
        var now = DateTime.UtcNow;
        var image = DefectImage.Create(
            result: await db.Results.SingleAsync(r => r.Id == resultId), file: file,
            storageKey: DefectImage.StorageKeyFor(id: Guid.NewGuid(), uploadedAtUtc: now, extension: file.Extension), uploadedBy: "qa", uploadedAtUtc: now);
        arrange(image);
        await scope.ServiceProvider.GetRequiredService<IImageStore>().SaveAsync(image.StorageKey, file.Content, CancellationToken.None);
        db.DefectImages.Add(image);
        await db.SaveChangesAsync();
        return image.Id;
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
    public async Task 上傳不等模型_立即回應排隊中_結果由背景worker寫回()
    {
        var id = await ImportPanel(date: "2026-10-20", serial: "P-IMG-20");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Particle", confidence: 0.75);
        fixture.Gemini.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = fixture.Gemini.Hold;

        // 模型還卡著，上傳就已經回應了（要是上傳還在等模型，這裡會逾時）
        var queued = await UploadQueued(id, Png("img-20")).WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Gemini.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var whileWaiting = (await ReadJson(await Qa.GetAsync($"/api/results/{id}/images"))).EnumerateArray().Single().GetProperty("ai");
        release.SetResult();
        var done = await WaitForAi(id, queued);

        Assert.Contains(queued.GetProperty("ai").GetProperty("status").GetString(), new[] { "Queued", "Processing" });
        Assert.Equal("Processing", whileWaiting.GetProperty("status").GetString());
        Assert.False(whileWaiting.GetProperty("canReassess").GetBoolean());
        Assert.Equal(("Succeeded", "Particle"), (done.GetProperty("ai").GetProperty("status").GetString(), done.GetProperty("ai").GetProperty("defectType").GetString()));
    }

    [Fact]
    public async Task 程序重啟前留下的排隊中影像_worker輪詢時會接著處理()
    {
        // 直接在資料庫留一張「排隊中」、不叫醒 worker：等於程序在排進佇列後就重啟了，只能靠輪詢撿起來
        var id = await ImportPanel(date: "2026-10-21", serial: "P-IMG-21");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.66);

        var imageId = await SeedImage(resultId: id, marker: "img-21", arrange: _ => { });
        var done = await AiWait.UntilDoneAsync(client: Qa, resultId: id, imageId: imageId);

        Assert.Equal(("Succeeded", 0.66), (done.GetProperty("ai").GetProperty("status").GetString(), done.GetProperty("ai").GetProperty("confidence").GetDouble()));
    }

    [Fact]
    public async Task 處理中卡住超過60秒_例如worker在等模型時程序重啟_worker自動接手()
    {
        var id = await ImportPanel(date: "2026-10-22", serial: "P-IMG-22");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Mura", confidence: 0.55);
        var before = fixture.Gemini.Received.Count;

        // 上一個 worker 在 61 秒前取走、之後就沒消息了
        var imageId = await SeedImage(resultId: id, marker: "img-22",
            arrange: image => image.BeginProcessing(DateTime.UtcNow - DefectImage.StaleAfter - TimeSpan.FromSeconds(1)));
        fixture.WakeAiWorker();
        var done = await AiWait.UntilDoneAsync(client: Qa, resultId: id, imageId: imageId);

        Assert.Equal(("Succeeded", "Mura"), (done.GetProperty("ai").GetProperty("status").GetString(), done.GetProperty("ai").GetProperty("defectType").GetString()));
        Assert.Equal(before + 1, fixture.Gemini.Received.Count);
    }

    [Fact]
    public async Task 處理中卻沒有開始時間的舊資料_worker當成卡住接手()
    {
        // 加 AiRequestedAtUtc 欄位之前就停在處理中的列：遷移後是「處理中＋NULL」，不接手的話前端會一直輪詢
        var id = await ImportPanel(date: "2026-10-24", serial: "P-IMG-24");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.7);
        var imageId = await SeedImage(resultId: id, marker: "img-24", arrange: image => image.BeginProcessing(DateTime.UtcNow));
        using (var scope = fixture.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AoiDbContext>().DefectImages
                .Where(i => i.Id == imageId)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.AiRequestedAtUtc, (DateTime?)null));

        fixture.WakeAiWorker();
        var done = await AiWait.UntilDoneAsync(client: Qa, resultId: id, imageId: imageId);

        Assert.Equal("Succeeded", done.GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public async Task 一直在中途中斷_接手次數用完_記成失敗_不再呼叫模型()
    {
        var id = await ImportPanel(date: "2026-10-25", serial: "P-IMG-25");
        var before = fixture.Gemini.Received.Count;

        // 已經被取走 3 次、每次都沒下文，最後一次也已經卡超過 60 秒
        var imageId = await SeedImage(resultId: id, marker: "img-25", arrange: image =>
        {
            var start = DateTime.UtcNow - DefectImage.StaleAfter * (DefectImage.MaxProcessingAttempts + 1);
            foreach (var n in Enumerable.Range(0, DefectImage.MaxProcessingAttempts))
                image.BeginProcessing(start + DefectImage.StaleAfter * n);
        });
        fixture.WakeAiWorker();
        var done = await AiWait.UntilDoneAsync(client: Qa, resultId: id, imageId: imageId);

        Assert.Equal("Failed", done.GetProperty("ai").GetProperty("status").GetString());
        Assert.Contains("中途中斷", done.GetProperty("ai").GetProperty("error").GetString());
        Assert.True(done.GetProperty("ai").GetProperty("canReassess").GetBoolean());
        Assert.Equal(before, fixture.Gemini.Received.Count);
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
        await WaitForAi(id, image);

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
        var accepted = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);
        var requeued = await ReadJson(accepted);
        var retried = await WaitForAi(id, requeued);
        var again = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);

        // 重新初判也只是排進佇列，馬上回 202
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(JsonValueKind.Null, requeued.GetProperty("ai").GetProperty("error").ValueKind);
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
        await WaitForAi(id, image);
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
        var stored = Assert.Single((await ReadJson(await Qa.GetAsync($"/api/results/{id}/images"))).EnumerateArray());
        await WaitForAi(id, stored);
        // 沒寫進資料庫的那份檔案也要清掉
        Assert.Single(Directory.GetFiles(fixture.ImageRoot, "*", SearchOption.AllDirectories), f => File.ReadAllBytes(f).SequenceEqual(Png("img-13")));
    }

    [Fact]
    public async Task 上傳後worker還在等模型時按重新初判_處理中還沒逾時_回409()
    {
        // 這裡的 409 來自 Domain 的時間檢查：讀出來就是「處理中、還沒超過 60 秒」，不會送 UPDATE。
        // 資料庫併發權杖擋下的情況見「讀出來之後被別人搶先開始」與「卡住超過 60 秒被重新排隊」兩個測試
        var id = await ImportPanel(date: "2026-10-14", serial: "P-IMG-14");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.9);
        fixture.Gemini.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = fixture.Gemini.Hold;

        var queued = await UploadQueued(id, Png("img-14"));
        await fixture.Gemini.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var meanwhile = await Qa.PostAsync($"/api/images/{queued.GetProperty("id").GetInt64()}/assessment", null);
        release.SetResult();
        var done = await WaitForAi(id, queued);

        Assert.Equal(HttpStatusCode.Conflict, meanwhile.StatusCode);
        Assert.Equal("Succeeded", done.GetProperty("ai").GetProperty("status").GetString());
    }

    [Fact]
    public async Task 兩人先後按重新初判_第一個還在等模型時_第二個一定回409_只問模型一次()
    {
        var id = await ImportPanel(date: "2026-10-15", serial: "P-IMG-15");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
        var failed = await Upload(id, Png("img-15"));
        var imageId = failed.GetProperty("id").GetInt64();
        var otherQa = await fixture.ClientAsAsync("qa2");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.7);
        fixture.Gemini.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = fixture.Gemini.Hold;
        var before = fixture.Gemini.Received.Count;

        // 第一個已經排進佇列、worker 取走後正卡在等模型
        var first = await Qa.PostAsync($"/api/images/{imageId}/assessment", null);
        await fixture.Gemini.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = await otherQa.PostAsync($"/api/images/{imageId}/assessment", null);
        release.SetResult();
        var done = await WaitForAi(id, failed);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("Succeeded", done.GetProperty("ai").GetProperty("status").GetString());
        Assert.Equal(before + 1, fixture.Gemini.Received.Count);
    }

    [Fact]
    public async Task 讀出來之後被別人搶先開始_資料庫併發權杖擋下_不會再問一次模型()
    {
        var id = await ImportPanel(date: "2026-10-17", serial: "P-IMG-17");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
        var imageId = (await Upload(id, Png("img-17"))).GetProperty("id").GetInt64();

        // A 先把影像讀出來（記憶體裡是「失敗」），還沒寫回去之前，B 透過 API 重新初判成功
        using var scope = fixture.Factory.Services.CreateScope();
        var staleImage = await scope.ServiceProvider.GetRequiredService<AoiDbContext>().DefectImages.SingleAsync(i => i.Id == imageId);
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Particle", confidence: 0.8);
        Assert.Equal(HttpStatusCode.Accepted, (await (await fixture.ClientAsAsync("qa2")).PostAsync($"/api/images/{imageId}/assessment", null)).StatusCode);
        await AiWait.UntilDoneAsync(client: Qa, resultId: id, imageId: imageId);
        var before = fixture.Gemini.Received.Count;

        // A 照記憶體裡的狀態判斷可以重試，但 UPDATE 帶著舊的 AiStatus／AiRequestedAtUtc 當條件，一列都更新不到
        var service = scope.ServiceProvider.GetRequiredService<DefectImageService>();
        await Assert.ThrowsAsync<AssessmentInProgressException>(() => service.ReassessAsync(staleImage, CancellationToken.None));

        Assert.Equal(before, fixture.Gemini.Received.Count);
        var current = (await ReadJson(await Qa.GetAsync($"/api/results/{id}/images"))).EnumerateArray().Single().GetProperty("ai");
        Assert.Equal(("Succeeded", "Particle"), (current.GetProperty("status").GetString(), current.GetProperty("defectType").GetString()));
    }

    [Fact]
    public async Task 卡住超過60秒被人重新排隊_原本那次的結果寫不回去()
    {
        // 用可以手動快轉的時鐘，不必真的等 60 秒。這個 factory 不跑自己的 worker，佇列只由主 factory 的 worker（真的時鐘）處理
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            ApiFixture.RemoveBackgroundWorkers(services);
        }));
        var qa = await fixture.ClientAsAsync("qa", factory);
        var qa2 = await fixture.ClientAsAsync("qa2", factory);
        var id = await ImportPanel(date: "2026-10-18", serial: "P-IMG-18");

        // worker 取走後卡在等模型，它拿到的會是「真不良」
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.9);
        fixture.Gemini.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = fixture.Gemini.Hold;
        var queued = await UploadQueued(id, Png("img-18"), client: qa);
        fixture.WakeAiWorker();
        await fixture.Gemini.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // 超過 60 秒還沒結果，視為中斷；qa2 重新排隊，下一次 worker 拿到「疑似誤判」
        clock.Advance(DefectImage.StaleAfter + TimeSpan.FromSeconds(1));
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.6);
        var takeOver = await qa2.PostAsync($"/api/images/{queued.GetProperty("id").GetInt64()}/assessment", null);
        release.SetResult();
        var done = await WaitForAi(id, queued, client: qa);

        Assert.Equal(HttpStatusCode.Accepted, takeOver.StatusCode);
        // 卡住的那次寫回時被併發權杖擋下、結果丟掉；留下的是重新排隊之後那次的結果
        Assert.Equal(("Succeeded", "FalseCall"), (done.GetProperty("ai").GetProperty("status").GetString(), done.GetProperty("ai").GetProperty("verdict").GetString()));
    }

    [Fact]
    public async Task 能不能重新初判由伺服器算好_失敗的可以_有建議的不行()
    {
        var id = await ImportPanel(date: "2026-10-19", serial: "P-IMG-19");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
        var failed = await Upload(id, Png("img-19"));
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.6);
        var succeeded = await Upload(id, Png("img-19b"));

        Assert.True(failed.GetProperty("ai").GetProperty("canReassess").GetBoolean());
        Assert.False(succeeded.GetProperty("ai").GetProperty("canReassess").GetBoolean());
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
        {
            services.Configure<GeminiOptions>(o => o.ApiKey = "");
            ApiFixture.RemoveBackgroundWorkers(services);
        }));
        var qa = await fixture.ClientAsAsync("qa", withoutKey);
        var id = await ImportPanel(date: "2026-10-07", serial: "P-IMG-7");
        var before = fixture.Gemini.Received.Count;

        var image = await UploadQueued(id, Png("img-7"), client: qa);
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
        // 只有 2 片：跟初判評估一樣，樣本不夠不給百分比
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("agreementRate").ValueKind);
        Assert.Equal(1, summary.GetProperty("aiDefectHumanFalseCall").GetInt32());
    }

    [Fact]
    public async Task AI初判評估_依缺陷類型的混淆矩陣與信心門檻_樣本少時不給百分比()
    {
        const string Date = "2026-10-23";
        var scratchHit = await ImportPanel(date: Date, serial: "P-EVA-1");
        var scratchWrongType = await ImportPanel(date: Date, serial: "P-EVA-2");
        var muraMissed = await ImportPanel(date: Date, serial: "P-EVA-3", verdict: "NG,Mura");
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Scratch", confidence: 0.95);
        await Upload(scratchHit, Png("eva-1"));
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "ConfirmedDefect", defectType: "Particle", confidence: 0.75);
        await Upload(scratchWrongType, Png("eva-2"));
        fixture.Gemini.Respond = () => FakeGeminiHandler.Suggestion(verdict: "FalseCall", defectType: "None", confidence: 0.6);
        await Upload(muraMissed, Png("eva-3"));
        foreach (var id in new[] { scratchHit, scratchWrongType, muraMissed })
            await Qa.PatchAsJsonAsync($"/api/results/{id}/review", new { status = "ConfirmedDefect", seenStatus = "Pending" });

        var report = await ReadJson(await Qa.GetAsync($"/api/reports/ai-evaluation?from={Date}&to={Date}"));

        Assert.Equal(3, report.GetProperty("panels").GetInt32());
        Assert.Equal(2, report.GetProperty("overall").GetProperty("aiDefectHumanDefect").GetInt32());
        Assert.Equal(1, report.GetProperty("overall").GetProperty("aiFalseCallHumanDefect").GetInt32());
        var scratch = report.GetProperty("byDefectType").EnumerateArray().Single(d => d.GetProperty("aoiDefectType").GetString() == "Scratch");
        Assert.Equal((1, 2), (scratch.GetProperty("defectTypeMatch").GetProperty("count").GetInt32(), scratch.GetProperty("defectTypeMatch").GetProperty("outOf").GetInt32()));
        var strict = report.GetProperty("thresholds").EnumerateArray().Single(t => t.GetProperty("minConfidence").GetDouble() == 0.9);
        Assert.Equal((1, 3), (strict.GetProperty("coverage").GetProperty("count").GetInt32(), strict.GetProperty("coverage").GetProperty("outOf").GetInt32()));
        // 只有 3 片：不給百分比，標成樣本不足
        Assert.Equal(JsonValueKind.Null, report.GetProperty("agreement").GetProperty("rate").ValueKind);
        Assert.True(report.GetProperty("agreement").GetProperty("isSmallSample").GetBoolean());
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
