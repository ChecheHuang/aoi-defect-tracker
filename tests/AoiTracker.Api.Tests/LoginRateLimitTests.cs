using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AoiTracker.Api.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
    // Docker Desktop 把主機埠轉進容器時，連線來源是 Docker 網路的閘道，它也在信任網段裡
    private const string DockerGateway = "10.0.0.1";
    // 正式環境：Caddy 在 edge 網路上的位址
    private const string CaddyAddress = "10.0.0.7";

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

    /// <summary>knownNetworks、forwardLimit 走跟正式環境一樣的設定鍵（ReverseProxy:*），順便測到 Program.cs 的接線。</summary>
    private WebApplicationFactory<Program> Factory(string remoteAddress, string? knownNetworks = null, string? forwardLimit = null) =>
        fixture.Factory.WithWebHostBuilder(host =>
        {
            if (knownNetworks is not null) host.UseSetting("ReverseProxy:KnownNetworks", knownNetworks);
            if (forwardLimit is not null) host.UseSetting("ReverseProxy:ForwardLimit", forwardLimit);
            host.ConfigureTestServices(services =>
            {
                services.Configure<LoginRateLimitOptions>(o => o.PermitPerMinute = Permit);
                services.AddSingleton<IStartupFilter>(new RemoteAddressFilter(IPAddress.Parse(remoteAddress)));
                ApiFixture.RemoveBackgroundWorkers(services);
            });
        });

    private static async Task<HttpResponseMessage> WrongPassword(WebApplicationFactory<Program> factory, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { username = "qa", password = "wrong" }) };
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        return await factory.CreateClient().SendAsync(request);
    }

    [Fact]
    public async Task 同一個IP超過上限_回429_帶Retry_After與中文訊息()
    {
        await using var factory = Factory("198.51.100.1", knownNetworks: null);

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
        await using var factory = Factory("198.51.100.2", knownNetworks: null);
        for (var i = 0; i < Permit; i++) await WrongPassword(factory);

        var response = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "qa", password = "demo-qa" });

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task Microsoft登入的nonce與換token也在同一個限流裡()
    {
        await using var factory = Factory("198.51.100.3", knownNetworks: null);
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
        await using var factory = Factory(NginxAddress, knownNetworks: DockerNetwork);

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
        await using var factory = Factory("198.51.100.4", knownNetworks: null);

        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: $"203.0.113.{20 + i}");
        var response = await WrongPassword(factory, forwardedFor: "203.0.113.99");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task 預設一層_本機Docker閘道也在信任網段_偽造的X_Forwarded_For換不到新的額度()
    {
        await using var factory = Factory(NginxAddress, knownNetworks: DockerNetwork);

        // Nginx 把閘道位址附加在使用者自己帶的值後面；只取最後一個，所以每次換假位址還是同一桶
        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: $"203.0.113.{40 + i}, {DockerGateway}");
        var response = await WrongPassword(factory, forwardedFor: $"203.0.113.99, {DockerGateway}");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task 正式環境兩層_Caddy後面不同使用者分開算_使用者偽造的值被Caddy取代所以無效()
    {
        await using var factory = Factory(NginxAddress, knownNetworks: DockerNetwork, forwardLimit: "2");

        // Caddy 不信任使用者帶的 X-Forwarded-For，整個換成真正的來源；Nginx 再附加 Caddy 的位址。
        // 使用者怎麼偽造，到 API 都是「真正的來源, Caddy」
        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: $"203.0.113.30, {CaddyAddress}");
        var sameUser = await WrongPassword(factory, forwardedFor: $"203.0.113.30, {CaddyAddress}");
        var otherUser = await WrongPassword(factory, forwardedFor: $"203.0.113.31, {CaddyAddress}");
        // 萬一 Caddy 設成保留使用者的值（trusted_proxies 設錯）：只往左取兩層，最左邊偽造的還是拿不到
        var spoofedLeft = await WrongPassword(factory, forwardedFor: $"192.0.2.99, 203.0.113.30, {CaddyAddress}");

        Assert.Equal(HttpStatusCode.TooManyRequests, sameUser.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherUser.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofedLeft.StatusCode);
    }

    [Fact]
    public async Task 層數設太多_遇到不信任的位址就停_但信任網段裡的人可以偽造()
    {
        await using var factory = Factory(NginxAddress, knownNetworks: DockerNetwork, forwardLimit: "5");

        // 真正的來源 203.0.113.50 不在信任網段，不會再往左採用它前面的假位址
        for (var i = 0; i < Permit; i++) await WrongPassword(factory, forwardedFor: $"192.0.2.{i + 1}, 203.0.113.50, {CaddyAddress}");
        var outsider = await WrongPassword(factory, forwardedFor: $"192.0.2.99, 203.0.113.50, {CaddyAddress}");
        // 沒有 Caddy、從 Docker 閘道（信任網段）直接連到 web 容器時，第二層就是使用者自己寫的值：每換一個假位址就是新的一桶
        var fromGateway = new List<HttpStatusCode>();
        for (var i = 0; i <= Permit; i++) fromGateway.Add((await WrongPassword(factory, forwardedFor: $"198.18.0.{i + 1}, {DockerGateway}")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, outsider.StatusCode);
        Assert.All(fromGateway, status => Assert.Equal(HttpStatusCode.Unauthorized, status));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("6")]
    [InlineData("abc")]
    public void 層數設定不合法_API啟動失敗(string forwardLimit)
    {
        using var factory = Factory(NginxAddress, knownNetworks: DockerNetwork, forwardLimit: forwardLimit);

        var error = Assert.ThrowsAny<Exception>(() => factory.Server);

        Assert.Contains("ReverseProxy:ForwardLimit", error.ToString());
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
