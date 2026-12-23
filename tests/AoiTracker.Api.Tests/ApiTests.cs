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
public sealed class ApiTests(ApiFixture fixture)
{
    private const string Header = "machine_code,panel_serial,inspected_at,verdict,defect_type\n";

    // 每個測試用自己的日期，共用同一個資料庫也不會互相影響
    private static string Csv(string date, params string[] rows) =>
        Header + string.Join("\n", rows.Select(r => r.Replace("{d}", date))) + "\n";

    private HttpClient Client => fixture.Factory.CreateClient();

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
    public async Task 複判待複判的NG片成功_再複判一次回400()
    {
        var id = await ImportOnePendingNg(date: "2026-11-04", serial: "P-REV-1");

        var first = await Review(id, status: "ConfirmedDefect");
        var second = await Review(id, status: "FalseCall");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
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

        seenByA.ApplyReview(ReviewDecision.Create(ReviewStatus.ConfirmedDefect, "qa1", now, null));
        seenByB.ApplyReview(ReviewDecision.Create(ReviewStatus.FalseCall, "qa2", now, null));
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
    public async Task 健康檢查端點回200(string path)
    {
        var response = await Client.GetAsync(path);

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

    private Task<HttpResponseMessage> Review(long id, string status) =>
        Client.PatchAsJsonAsync($"/api/results/{id}/review", new { status, reviewedBy = "qa" });
}
