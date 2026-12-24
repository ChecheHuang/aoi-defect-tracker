using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Auth;

/// <summary>不用登入的登入端點（帳號密碼、Microsoft 登入與它的 nonce）依來源 IP 限流，擋暴力猜密碼與灌爆換 token 的請求。</summary>
public sealed class LoginRateLimitOptions
{
    public const string Section = "Auth:RateLimit";
    public const string PolicyName = "login";

    /// <summary>
    /// 同一個 IP 每分鐘最多幾次（三個端點合計；一次 Microsoft 登入用掉 2 次）。
    /// 工廠裡很多人共用同一個對外 IP（NAT）時，交班時段要夠大家登入，所以不設得太小
    /// </summary>
    public int PermitPerMinute { get; set; } = 30;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
}

public static class LoginRateLimit
{
    public static IServiceCollection AddLoginRateLimit(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<LoginRateLimitOptions>()
            .Bind(configuration.GetSection(LoginRateLimitOptions.Section))
            .Validate(o => o.PermitPerMinute > 0, "Auth:RateLimit:PermitPerMinute 必須是正整數")
            .ValidateOnStart();

        return services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(LoginRateLimitOptions.PolicyName, context =>
            {
                var permit = context.RequestServices.GetRequiredService<IOptions<LoginRateLimitOptions>>().Value.PermitPerMinute;
                // RemoteIpAddress 在 Nginx 後面是經過 UseForwardedHeaders 換成的真實來源 IP（見 Program.cs）；拿不到時全部算同一桶
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = LoginRateLimitOptions.Window, QueueLimit = 0 });
            });
            limiter.OnRejected = async (rejected, ct) =>
            {
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    rejected.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                await Results.Problem(title: "嘗試太多次，請稍後再試", statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(rejected.HttpContext);
            };
        });
    }

    /// <summary>
    /// 只相信這些網段送來的 X-Forwarded-For（Nginx 所在的 Docker 網路）。設定 <c>ReverseProxy:KnownNetworks</c>，CIDR 用逗號分隔；
    /// 沒設定時只相信本機（ASP.NET Core 的預設），經過 Nginx 的請求就全部算成 Nginx 的 IP。
    /// </summary>
    public static IReadOnlyList<IPNetwork> KnownProxyNetworks(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(IPNetwork.Parse)
            .ToList();

    /// <summary>沒設定 <c>ReverseProxy:ForwardLimit</c> 時只有 Nginx 一層。</summary>
    public const int DefaultForwardLimit = 1;

    /// <summary>
    /// 往左取超過這麼多層多半是設錯：每多一層，就多一段「只要能直接連到上一層代理就能偽造」的位址。
    /// Caddy → Nginx 是 2 層，留一點空間給前面再多一個 CDN／負載平衡器
    /// </summary>
    public const int MaxForwardLimit = 5;

    /// <summary>
    /// X-Forwarded-For 從右往左最多採用幾個（ASP.NET Core 的 <c>ForwardedHeadersOptions.ForwardLimit</c>）。設定 <c>ReverseProxy:ForwardLimit</c>：
    /// 只有 Nginx 時是 1（預設）；前面還有 Caddy 時是 2，跳過 Nginx 附加的 Caddy 位址，取 Caddy 替使用者填的那一個。
    /// 每往左一層，目前的來源也要在信任網段裡才會繼續（中介軟體內建的行為），所以設太多不會跳過不信任的位址，
    /// 但信任網段裡的人（例如能直接連到 web 容器主機埠的人）多了一層可以偽造。不是 1～<see cref="MaxForwardLimit"/> 的整數就讓啟動失敗
    /// </summary>
    public static int ForwardLimit(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DefaultForwardLimit;
        if (!int.TryParse(text.Trim(), out var limit) || limit < 1 || limit > MaxForwardLimit)
            throw new InvalidOperationException($"ReverseProxy:ForwardLimit 必須是 1～{MaxForwardLimit} 的整數（反向代理的層數），目前是「{text}」");
        return limit;
    }
}
