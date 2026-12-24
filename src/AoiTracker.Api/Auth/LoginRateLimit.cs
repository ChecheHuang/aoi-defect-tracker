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
}
