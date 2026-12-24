using System.Net;
using System.Net.Http.Json;
using AoiTracker.Api.Auth;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace AoiTracker.Api.Tests;

/// <summary>
/// EntraSignIn 這個 migration 的回滾：資料庫裡已經有 Microsoft 帳號（PasswordHash 是 NULL）時，Down 要能整個走完，再 Up 回來。
/// 用的是全部測試共用的資料庫：同一個 collection 的測試不會同時跑，結束時一定回到最新版。
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class EntraMigrationTests(ApiFixture fixture)
{
    // EntraSignIn 的前一個 migration（兩個 provider 的 Id 時間不同，用名稱指定）
    private const string PreviousMigration = "AssessmentAttempts";

    private WebApplicationFactory<Program> EntraFactory() =>
        fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.Configure<EntraOptions>(o =>
            {
                o.ClientId = FakeEntra.ClientId;
                o.TenantId = FakeEntra.TenantId;
            });
            services.AddSingleton(FakeEntra.Metadata(FakeEntra.IssuerOf(FakeEntra.TenantId)));
            ApiFixture.RemoveBackgroundWorkers(services);
        }));

    private static async Task<HttpStatusCode> SignInWithMicrosoft(WebApplicationFactory<Program> factory, string oid)
    {
        var client = factory.CreateClient();
        var nonce = (await (await client.PostAsync("/api/auth/entra/nonce", null)).Content.ReadFromJsonAsync<Dictionary<string, string>>())!["nonce"];
        return (await client.PostAsJsonAsync("/api/auth/entra", new { idToken = FakeEntra.IdToken(nonce, oid) })).StatusCode;
    }

    [Fact]
    public async Task 有Microsoft帳號時回滾再升級_都能走完_回滾後的帳號不能用密碼登入()
    {
        await using var factory = EntraFactory();
        var oid = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.OK, await SignInWithMicrosoft(factory, oid));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AoiDbContext>();
        var migrator = db.GetService<IMigrator>();
        string? hashAfterRollback;
        try
        {
            await migrator.MigrateAsync(PreviousMigration);
            // 回滾後模型與資料表對不上，直接下 SQL（雙引號的識別字在 Oracle 與 SQL Server 都通）
            hashAfterRollback = await db.Database
                .SqlQuery<string>($"SELECT \"PasswordHash\" AS \"Value\" FROM \"APP_USERS\" WHERE \"Username\" = {"entra-" + oid}")
                .SingleAsync();
        }
        finally
        {
            // 不管回滾成不成功都升回最新版，後面的測試才有正確的資料表
            await migrator.MigrateAsync();
        }

        Assert.Equal("AA==", hashAfterRollback);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        // 回滾時填的是「格式對、永遠比對不到」的雜湊：拿替身雜湊的密碼（demo-viewer）也登不進去，而且不是 500
        var passwordLogin = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = $"entra-{oid}", password = "demo-viewer" });
        Assert.Equal(HttpStatusCode.Unauthorized, passwordLogin.StatusCode);
        // 升級回來之後 Microsoft 登入照常（新的帳號）
        Assert.Equal(HttpStatusCode.OK, await SignInWithMicrosoft(factory, Guid.NewGuid().ToString()));
    }
}
