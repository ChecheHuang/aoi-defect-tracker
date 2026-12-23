using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Tests;

[Collection(ApiCollection.Name)]
public sealed class ApiTests(ApiFixture fixture) : IAsyncLifetime
{
    private const string Header = "machine_code,panel_serial,inspected_at,verdict,defect_type\n";

    // 每個測試用自己的日期，共用同一個資料庫也不會互相影響
    private static string Csv(string date, params string[] rows) =>
        Header + string.Join("\n", rows.Select(r => r.Replace("{d}", date))) + "\n";

    // 大部分測試需要匯入與複判，預設用品管人員登入
    private HttpClient Client { get; set; } = null!;

    public async Task InitializeAsync() => Client = await fixture.ClientAsAsync("qa");

    public Task DisposeAsync() => Task.CompletedTask;

    private static MultipartFormDataContent CsvForm(string fileName, string content) =>
        new() { { new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", fileName } };

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task 匯入後可依日期查到結果_時間以UTC回傳()
    {
        var csv = Csv("2026-11-01", "AOI-01,P-IMP-1,{d}T20:00:00,OK,", "AOI-02,P-IMP-2,{d}T20:00:01,NG,Scratch");

        var import = await ReadJson(await Client.PostAsync("/api/batches", CsvForm("a.csv", csv)));
        Assert.Equal(2, import.GetProperty("accepted").GetInt32());

        var page = await ReadJson(await Client.GetAsync("/api/results?from=2026-11-01&to=2026-11-01"));
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        // 台灣 20:00 = UTC 12:00，且要帶 Z
        Assert.Contains(page.GetProperty("items").EnumerateArray(),
            i => i.GetProperty("panelSerial").GetString() == "P-IMP-1"
                 && i.GetProperty("inspectedAtUtc").GetString() == "2026-11-01T12:00:00Z");
    }

    [Fact]
    public async Task 重複匯入同一份檔案_不會新增重複列()
    {
        var csv = Csv("2026-11-02", "AOI-01,P-DUP-1,{d}T10:00:00,OK,");
        await Client.PostAsync("/api/batches", CsvForm("a.csv", csv));

        var second = await ReadJson(await Client.PostAsync("/api/batches", CsvForm("a.csv", csv)));

        Assert.Equal(0, second.GetProperty("accepted").GetInt32());
        Assert.Equal(1, second.GetProperty("duplicates").GetInt32());
        var page = await ReadJson(await Client.GetAsync("/api/results?from=2026-11-02&to=2026-11-02"));
        Assert.Equal(1, page.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task 多人同時匯入同一份檔案_只有一份寫入_其餘回409或全部算重複()
    {
        const int RowCount = 400;
        const int Uploads = 6;
        var rows = Enumerable.Range(0, RowCount)
            .Select(i => $"AOI-01,P-CON-{i},{{d}}T10:{i / 60:00}:{i % 60:00},OK,")
            .ToArray();
        var csv = Csv("2026-11-07", rows);

        var responses = await Task.WhenAll(
            Enumerable.Range(0, Uploads).Select(_ => Client.PostAsync("/api/batches", CsvForm("c.csv", csv))));

        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
        var accepted = await Task.WhenAll(responses.Where(r => r.IsSuccessStatusCode).Select(ReadJson));
        Assert.Equal(RowCount, accepted.Sum(a => a.GetProperty("accepted").GetInt32()));
        var page = await ReadJson(await Client.GetAsync("/api/results?from=2026-11-07&to=2026-11-07&pageSize=1"));
        Assert.Equal(RowCount, page.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task 同一片面板序號大小寫不同_視為重複()
    {
        // SQL Server 預設不分大小寫、Oracle 分；不先統一的話，前者會撞唯一索引、後者會存成兩筆
        await Client.PostAsync("/api/batches", CsvForm("a.csv", Csv("2026-11-12", "AOI-01,P-CASE-1,{d}T10:00:00,OK,")));

        var second = await Client.PostAsync("/api/batches", CsvForm("b.csv", Csv("2026-11-12", "AOI-01,p-case-1,{d}T10:00:00,OK,")));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, (await ReadJson(second)).GetProperty("duplicates").GetInt32());
    }

    [Theory]
    [InlineData("/api/results?to=2026-11-01")]
    [InlineData("/api/results?from=2026-11-01")]
    [InlineData("/api/results?from=2026-11-01&to=9999-12-31")]
    [InlineData("/api/results?from=2026-11-02&to=2026-11-01")]
    [InlineData("/api/reports/yield?to=2026-11-01")]
    [InlineData("/api/reports/defects?from=2026-11-01&to=9999-12-31")]
    [InlineData("/api/reports/yield.xlsx?to=2026-11-01")]
    public async Task 日期缺漏或超出範圍_回400(string path)
    {
        var response = await Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task 頁碼大到會溢位_回空的一頁而不是500()
    {
        var response = await Client.GetAsync("/api/results?from=2026-11-01&to=2026-11-01&page=2147483647&pageSize=200");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await ReadJson(response)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task 檔案超過大小上限_回400並說明上限()
    {
        var tooBig = Header + new string('x', 5 * 1024 * 1024);

        var response = await Client.PostAsync("/api/batches", CsvForm("big.csv", tooBig));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("5 MB", (await ReadJson(response)).GetProperty("title").GetString());
    }

    [Fact]
    public async Task 良率依日分組_台灣凌晨的資料算在當天而不是前一天()
    {
        // 台灣 11/13 00:30 = UTC 11/12 16:30。兩種資料庫把「加 8 小時再取日期」翻成不同的 SQL，所以要實際查
        var csv = Csv("2026-11-13", "AOI-02,P-DAY-1,{d}T00:30:00,OK,", "AOI-02,P-DAY-2,{d}T23:30:00,NG,Mura");
        await Client.PostAsync("/api/batches", CsvForm("d.csv", csv));

        var rows = await ReadJson(await Client.GetAsync("/api/reports/yield?from=2026-11-12&to=2026-11-14&groupBy=Day&machine=AOI-02"));

        var day = Assert.Single(rows.EnumerateArray());
        Assert.Equal("2026-11-13", day.GetProperty("group").GetString());
        Assert.Equal(2, day.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task 錯誤列略過並回報_其餘照常匯入()
    {
        var csv = Csv("2026-11-03",
            "AOI-01,P-ERR-1,{d}T10:00:00,OK,",
            "AOI-99,P-ERR-2,{d}T10:00:01,OK,",
            "AOI-01,P-ERR-3,{d}T10:00:02,NG,");

        var result = await ReadJson(await Client.PostAsync("/api/batches", CsvForm("e.csv", csv)));

        Assert.Equal(1, result.GetProperty("accepted").GetInt32());
        Assert.Equal(2, result.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task 不是csv或空檔案_回400()
    {
        var notCsv = await Client.PostAsync("/api/batches", CsvForm("a.txt", "x"));
        var empty = await Client.PostAsync("/api/batches", CsvForm("a.csv", ""));

        Assert.Equal(HttpStatusCode.BadRequest, notCsv.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task 改判要填理由_每次複判都留下一筆歷史_複判人員取自登入身分()
    {
        var id = await ImportOnePendingNg(date: "2026-11-04", serial: "P-REV-1");
        var otherQa = await fixture.ClientAsAsync("qa2");

        var first = await Review(id, status: "ConfirmedDefect");
        var withoutReason = await Review(id, status: "FalseCall", seen: "ConfirmedDefect", client: otherQa);
        var sameAsCurrent = await Review(id, status: "ConfirmedDefect", seen: "ConfirmedDefect", note: "再確認一次", client: otherQa);
        var withReason = await Review(id, status: "FalseCall", seen: "ConfirmedDefect", note: "擦拭後重看是灰塵", client: otherQa);

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withoutReason.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, sameAsCurrent.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, withReason.StatusCode);

        var history = (await ReadJson(await Client.GetAsync($"/api/results/{id}/reviews"))).EnumerateArray().ToList();
        Assert.Equal(2, history.Count);
        Assert.Equal(("Pending", "ConfirmedDefect", "qa"), Transition(history[0]));
        Assert.Equal(("ConfirmedDefect", "FalseCall", "qa2"), Transition(history[1]));
        Assert.Equal("擦拭後重看是灰塵", history[1].GetProperty("note").GetString());
        Assert.Equal(["品管一", "品管二"], history.Select(h => h.GetProperty("reviewedByName").GetString()));

        var page = await ReadJson(await Client.GetAsync("/api/results?from=2026-11-04&to=2026-11-04"));
        var current = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == id);
        Assert.Equal("FalseCall", current.GetProperty("reviewStatus").GetString());
        Assert.Equal("qa2", current.GetProperty("reviewedBy").GetString());
        Assert.Equal("品管二", current.GetProperty("reviewedByName").GetString());
    }

    [Fact]
    public async Task 複判人員不能由請求內容指定()
    {
        var id = await ImportOnePendingNg(date: "2026-11-08", serial: "P-SPOOF-1");

        await Client.PatchAsJsonAsync($"/api/results/{id}/review", new { status = "FalseCall", seenStatus = "Pending", reviewedBy = "老闆" });

        var history = await ReadJson(await Client.GetAsync($"/api/results/{id}/reviews"));
        Assert.Equal("qa", history.EnumerateArray().Single().GetProperty("reviewedBy").GetString());
    }

    [Fact]
    public async Task 畫面上還是待複判_但已被別人判過_回409且不會蓋掉對方的判斷()
    {
        var id = await ImportOnePendingNg(date: "2026-11-10", serial: "P-STALE-1");
        var otherQa = await fixture.ClientAsAsync("qa2");
        await Review(id, status: "ConfirmedDefect");

        // qa2 的畫面沒有重新整理，還以為是待複判；就算填了理由也不能當成改判
        var stale = await Review(id, status: "FalseCall", seen: "Pending", note: "我覺得是灰塵", client: otherQa);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var history = await ReadJson(await Client.GetAsync($"/api/results/{id}/reviews"));
        Assert.Equal("qa", history.EnumerateArray().Single().GetProperty("reviewedBy").GetString());
    }

    [Fact]
    public async Task 備註超過長度上限_回400()
    {
        var id = await ImportOnePendingNg(date: "2026-11-11", serial: "P-LONG-1");

        var response = await Review(id, status: "FalseCall", note: new string('字', 501));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task 查不存在的面板的複判歷史_回404()
    {
        var response = await Client.GetAsync("/api/results/999999999/reviews");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/results?from=2026-11-01&to=2026-11-01")]
    [InlineData("/api/reports/yield?from=2026-11-01&to=2026-11-01")]
    [InlineData("/api/reports/yield.xlsx?from=2026-11-01&to=2026-11-01")]
    [InlineData("/api/batches")]
    [InlineData("/api/machines")]
    [InlineData("/api/auth/me")]
    [InlineData("/api/results/1/images")]
    [InlineData("/api/images/1/content")]
    [InlineData("/api/reports/ai-agreement?from=2026-11-01&to=2026-11-01")]
    public async Task 沒登入_回401(string path)
    {
        var response = await fixture.Factory.CreateClient().GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task 檢視者可以查詢與看報表_不能匯入也不能複判()
    {
        var id = await ImportOnePendingNg(date: "2026-11-09", serial: "P-VIEW-1");
        var viewer = await fixture.ClientAsAsync("viewer");

        var query = await viewer.GetAsync("/api/results?from=2026-11-09&to=2026-11-09");
        var report = await viewer.GetAsync("/api/reports/yield?from=2026-11-09&to=2026-11-09");
        var history = await viewer.GetAsync($"/api/results/{id}/reviews");
        var import = await viewer.PostAsync("/api/batches", CsvForm("v.csv", Csv("2026-11-09", "AOI-01,P-VIEW-2,{d}T10:00:00,OK,")));
        var review = await Review(id, status: "FalseCall", client: viewer);

        Assert.Equal(HttpStatusCode.OK, query.StatusCode);
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, review.StatusCode);
    }

    [Theory]
    [InlineData("qa", "wrong-password")]
    [InlineData("nobody", "demo-nobody")]
    public async Task 帳號或密碼錯誤_回401且訊息相同(string username, string password)
    {
        var response = await fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username, password });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("帳號或密碼不正確", (await ReadJson(response)).GetProperty("title").GetString());
    }

    [Fact]
    public async Task 登入後可以取得自己的身分與角色_帳號不分大小寫()
    {
        var login = await fixture.Factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = " QA ", password = "demo-qa" });
        var me = await ReadJson(await Client.GetAsync("/api/auth/me"));

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal("qa", me.GetProperty("username").GetString());
        Assert.Equal("Qa", me.GetProperty("role").GetString());
    }

    [Fact]
    public async Task 竄改過的token_回401()
    {
        var client = fixture.Factory.CreateClient();
        var token = Client.DefaultRequestHeaders.Authorization!.Parameter!;
        // 改掉簽章的最後一個字元
        var tampered = token[..^1] + (token[^1] == 'A' ? 'B' : 'A');
        client.DefaultRequestHeaders.Authorization = new("Bearer", tampered);

        var response = await client.GetAsync("/api/machines");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task 複判不存在的id_回404()
    {
        var response = await Review(id: 999_999_999, status: "FalseCall");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task 同一片被兩個人同時複判_後存檔的丟併發例外()
    {
        var id = await ImportOnePendingNg(date: "2026-11-05", serial: "P-RACE-1");
        using var scopeA = fixture.Factory.Services.CreateScope();
        using var scopeB = fixture.Factory.Services.CreateScope();
        var dbA = scopeA.ServiceProvider.GetRequiredService<AoiDbContext>();
        var dbB = scopeB.ServiceProvider.GetRequiredService<AoiDbContext>();
        var seenByA = await dbA.Results.SingleAsync(r => r.Id == id);
        var seenByB = await dbB.Results.SingleAsync(r => r.Id == id);
        var now = DateTime.UtcNow;

        seenByA.ApplyReview(ReviewDecision.Create(ReviewStatus.ConfirmedDefect, ReviewStatus.Pending, "qa1", now, null));
        seenByB.ApplyReview(ReviewDecision.Create(ReviewStatus.FalseCall, ReviewStatus.Pending, "qa2", now, null));
        await dbA.SaveChangesAsync();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => dbB.SaveChangesAsync());
    }

    [Fact]
    public async Task 良率報表依機台分組_複判結果會影響實際良率()
    {
        var csv = Csv("2026-11-06",
            "AOI-01,P-RPT-1,{d}T10:00:00,OK,",
            "AOI-01,P-RPT-2,{d}T10:00:01,OK,",
            "AOI-01,P-RPT-3,{d}T10:00:02,OK,",
            "AOI-01,P-RPT-4,{d}T10:00:03,NG,Mura");
        await Client.PostAsync("/api/batches", CsvForm("r.csv", csv));

        var before = await Aoi01Yield();
        var pending = await ReadJson(await Client.GetAsync("/api/results?from=2026-11-06&to=2026-11-06&reviewStatus=Pending"));
        var ngId = pending.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("panelSerial").GetString() == "P-RPT-4")
            .GetProperty("id").GetInt64();
        await Review(ngId, status: "FalseCall");
        var after = await Aoi01Yield();

        Assert.Equal(4, before.GetProperty("total").GetInt32());
        Assert.Equal(3, before.GetProperty("aoiOk").GetInt32());
        Assert.Equal(1, before.GetProperty("pending").GetInt32());
        // 還沒複判的 NG 先算不良：3/4；判成誤判後算良品：4/4。AOI 良率不受複判影響
        Assert.Equal(0.75, before.GetProperty("actualYield").GetDouble());
        Assert.Equal(1.0, after.GetProperty("actualYield").GetDouble());
        Assert.Equal(0.75, after.GetProperty("aoiYield").GetDouble());
        Assert.Equal(0, after.GetProperty("pending").GetInt32());
    }

    private async Task<JsonElement> Aoi01Yield()
    {
        var rows = await ReadJson(await Client.GetAsync("/api/reports/yield?from=2026-11-06&to=2026-11-06&groupBy=machine"));
        return rows.EnumerateArray().Single(r => r.GetProperty("group").GetString() == "AOI-01");
    }

    [Fact]
    public async Task 匯出Excel回200()
    {
        var response = await Client.GetAsync("/api/reports/yield.xlsx?from=2026-11-06&to=2026-11-06");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/healthz/live")]
    [InlineData("/healthz/ready")]
    public async Task 健康檢查端點不用登入_回200(string path)
    {
        var response = await fixture.Factory.CreateClient().GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<long> ImportOnePendingNg(string date, string serial)
    {
        var csv = Csv(date, $"AOI-03,{serial},{{d}}T09:00:00,NG,Particle");
        await Client.PostAsync("/api/batches", CsvForm("p.csv", csv));
        var page = await ReadJson(await Client.GetAsync($"/api/results?from={date}&to={date}&reviewStatus=Pending"));
        return page.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("panelSerial").GetString() == serial)
            .GetProperty("id").GetInt64();
    }

    private Task<HttpResponseMessage> Review(long id, string status, string seen = "Pending", string? note = null, HttpClient? client = null) =>
        (client ?? Client).PatchAsJsonAsync($"/api/results/{id}/review", new { status, seenStatus = seen, note });

    private static (string? From, string? To, string? By) Transition(JsonElement reviewEvent) => (
        reviewEvent.GetProperty("fromStatus").GetString(),
        reviewEvent.GetProperty("toStatus").GetString(),
        reviewEvent.GetProperty("reviewedBy").GetString());
}
