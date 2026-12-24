using System.Net;
using AoiTracker.Api.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 確認 ASP.NET Core 內建 ForwardedHeadersMiddleware 的實際行為（登入限流靠它認出來源 IP），以及層數設定的檢查。
/// 直接跑中介軟體，不用起 API 與資料庫。
/// </summary>
public sealed class ForwardedHeadersTests
{
    private const string Nginx = "172.19.0.3";
    private const string DockerGateway = "172.19.0.1";
    private const string Caddy = "172.20.0.5";

    private static async Task<(string? RemoteIp, string RemainingForwardedFor)> Apply(int? forwardLimit, string peer, string forwardedFor)
    {
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = forwardLimit };
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.16.0.0/12"));
        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options));
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;

        await middleware.Invoke(context);

        return (context.Connection.RemoteIpAddress?.ToString(), context.Request.Headers["X-Forwarded-For"].ToString());
    }

    [Fact]
    public void 預設只處理一個_只信任本機()
    {
        var options = new ForwardedHeadersOptions();

        Assert.Equal(1, options.ForwardLimit);
        Assert.True(options.KnownIPNetworks.Single().Contains(IPAddress.Parse("127.0.0.1")));
        Assert.Equal(IPAddress.IPv6Loopback, options.KnownProxies.Single());
    }

    [Fact]
    public async Task 一層_從右邊取Nginx附加的位址_左邊偽造的留在標頭裡不採用()
    {
        var (ip, remaining) = await Apply(forwardLimit: 1, peer: Nginx, forwardedFor: $"192.0.2.99, {DockerGateway}");

        Assert.Equal(DockerGateway, ip);
        Assert.Equal("192.0.2.99", remaining);
    }

    [Fact]
    public async Task 兩層_Caddy後面取Caddy替使用者填的位址()
    {
        var (ip, _) = await Apply(forwardLimit: 2, peer: Nginx, forwardedFor: $"203.0.113.10, {Caddy}");

        Assert.Equal("203.0.113.10", ip);
    }

    [Fact]
    public async Task 兩層_本機Docker閘道也在信任網段_第二層就是使用者偽造的值()
    {
        var (ip, _) = await Apply(forwardLimit: 2, peer: Nginx, forwardedFor: $"192.0.2.99, {DockerGateway}");

        Assert.Equal("192.0.2.99", ip);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(null)]
    public async Task 層數再多_目前的來源不在信任網段就停止往左(int? forwardLimit)
    {
        var (ip, remaining) = await Apply(forwardLimit: forwardLimit, peer: Nginx, forwardedFor: $"192.0.2.99, 203.0.113.10, {Caddy}");

        Assert.Equal("203.0.113.10", ip);
        Assert.Equal("192.0.2.99", remaining);
    }

    [Fact]
    public async Task 沒有上限_整串都在信任網段時一路取到最左邊()
    {
        var (ip, _) = await Apply(forwardLimit: null, peer: Nginx, forwardedFor: $"192.0.2.99, 172.18.0.9, 172.17.0.4, {Caddy}");

        Assert.Equal("192.0.2.99", ip);
    }

    [Fact]
    public async Task 連進來的不是信任的代理_整個標頭不採用()
    {
        var (ip, _) = await Apply(forwardLimit: 2, peer: "198.51.100.7", forwardedFor: $"203.0.113.10, {Caddy}");

        Assert.Equal("198.51.100.7", ip);
    }

    [Fact]
    public async Task 遇到不是IP的值就停_已經處理的保留()
    {
        var (ip, _) = await Apply(forwardLimit: 2, peer: Nginx, forwardedFor: $"not-an-ip, {Caddy}");

        Assert.Equal(Caddy, ip);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData(" 2 ", 2)]
    [InlineData("5", 5)]
    public void 層數設定_沒設定是一層(string? text, int expected)
    {
        Assert.Equal(expected, LoginRateLimit.ForwardLimit(text));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("6")]
    [InlineData("two")]
    [InlineData("1.5")]
    public void 層數設定_不是1到5的整數就拒絕(string text)
    {
        var error = Assert.Throws<InvalidOperationException>(() => LoginRateLimit.ForwardLimit(text));

        Assert.Contains("ReverseProxy:ForwardLimit", error.Message);
    }
}
