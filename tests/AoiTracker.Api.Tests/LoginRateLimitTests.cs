using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AoiTracker.Api.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 登入端點依來源 IP 限流。TestServer 沒有真的連線，用 startup filter 把「連進來的 IP」設成指定值，
/// 模擬直接連進來的使用者、或 Nginx（Docker 網路裡的位址）轉進來的請求。
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class LoginRateLimitTests(ApiFixture fixture)
{
    private const int Permit = 3;
    private const string NginxAddress = "10.0.0.5";
    private const string DockerNetwork = "10.0.0.0/8";

    private sealed class RemoteAddressFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = address;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private WebApplicationFactory<Program> Factory(string remoteAddress, bool trustDockerNetwork) =>
        fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.Configure<LoginRateLimitOptions>(o => o.PermitPerMinute = Permit);
            services.AddSingleton<IStartupFilter>(new RemoteAddressFilter(IPAddress.Parse(remoteAddress)));
            if (trustDockerNetwork)
                services.Configure<ForwardedHeadersOptions>(o => o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(DockerNetwork)));
            ApiFixture.RemoveBackgroundWorkers(services);
        }));

    private static async Task<HttpResponseMessage> WrongPassword(WebApplicationFactory<Program> factory, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { username = "qa", password = "wrong" }) };
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        return await factory.CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task 同一個IP超過上限_回429_帶Retry_After與中文訊息()
    {
        await using var factory = Factory("198.51.100.1", trustDockerNetwork: false);

        var allowed = new List<HttpStatusCode>();
        for (var i = 0; i < Permit; i++) allowed.Add((await WrongPassword(factory)).StatusCode);
        var rejected = await WrongPassword(factory);

        Assert.All(allowed, status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(rejected.Headers.RetryAfter is not null);
        Assert.Equal("嘗試太多次，請稍後再試", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task 正確的密碼也算次數_超過上限一樣429()
    {
        await using var factory = Factory("198.51.100.2", trustDockerNetwork: false);
        for (var i = 0; i < Permit; i++) await WrongPassword(factory);

        var response = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "qa", password = "demo-qa" });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Microsoft登入的nonce與換token也在同一個限流裡()
    {
        await using var factory = Factory("198.51.100.3", trustDockerNetwork: false);
        var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < Permit; i++) statuses.Add((await client.PostAsJsonAsync("/api/auth/entra", new { idToken = "x" })).StatusCode);
        var nonce = await client.PostAsync("/api/auth/entra/nonce", null);

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, nonce.StatusCode);
    }

    [Fact]
    public async Task 經過信任的Nginx_依X_Forwarded_For分開計算()
    {
        await using var factory = Factory(NginxAddress, trustDockerNetwork: true);

        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: "203.0.113.10");
        var sameUser = await WrongPassword(factory, forwardedFor: "203.0.113.10");
        var otherUser = await WrongPassword(factory, forwardedFor: "203.0.113.11");
        // 使用者自己在前面塞一個假位址：Nginx 會把真的來源附加在最後，只採用最後一個
        var spoofed = await WrongPassword(factory, forwardedFor: "192.0.2.99, 203.0.113.10");

        Assert.Equal(HttpStatusCode.TooManyRequests, sameUser.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherUser.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofed.StatusCode);
    }

    [Fact]
    public async Task 不是信任的代理_自己帶X_Forwarded_For換不到新的額度()
    {
        await using var factory = Factory("198.51.100.4", trustDockerNetwork: false);

        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: $"203.0.113.{20 + i}");
        var response = await WrongPassword(factory, forwardedFor: "203.0.113.99");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public void 信任網段的設定_解析CIDR清單()
    {
        var networks = LoginRateLimit.KnownProxyNetworks(" 172.16.0.0/12, 10.0.0.0/8 ");

        Assert.Equal(2, networks.Count);
        Assert.True(networks[0].Contains(IPAddress.Parse("172.18.0.3")));
        Assert.Empty(LoginRateLimit.KnownProxyNetworks(null));
    }
}
