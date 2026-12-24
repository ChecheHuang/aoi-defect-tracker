using System.Security.Claims;
using AoiTracker.Domain;
using AoiTracker.Domain.Auth;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Validators;

namespace AoiTracker.Api.Auth;

/// <summary>
/// 驗證前端從 Entra 拿到的 ID token：簽章（JWKS）、iss、aud、效期、演算法、token 類型、nonce，
/// 並擋掉 access token。通過才回傳身分；任何一項不過都回 null，原因只寫 log。
/// </summary>
public sealed class EntraTokenValidator(
    IOptions<EntraOptions> options,
    EntraMetadata metadata,
    LoginNonces nonces,
    TimeProvider clock,
    ILogger<EntraTokenValidator> logger)
{
    // 伺服器之間時鐘難免差一點；Entra 的 token 本身一小時就過期，容忍 2 分鐘影響不大
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    // ID token 只拿來「剛登入時換一次本系統的 token」。限制簽發後多久內才能換，
    // 被偷走的舊 ID token（例如留在 log 或瀏覽器歷史裡）就沒辦法拿來換
    public static readonly TimeSpan MaxIdTokenAge = TimeSpan.FromMinutes(10);

    private const string TenantClaim = "tid";

    // 只有 access token（或應用程式自己拿的 token）才有的 claim：scp 是委派權限、idtyp 是 token 種類、
    // azp／appid 是「替哪個應用程式簽的」（v2／v1 access token）。ID token 一個都不會有
    private static readonly string[] AccessTokenClaims = ["scp", "idtyp", "azp", "appid"];

    public async Task<ExternalIdentity?> ValidateAsync(string idToken, CancellationToken ct)
    {
        var entra = options.Value;
        if (!entra.IsEnabled) return null;

        // 先確認拿得到 metadata；Microsoft 連不上時在冷卻期間直接失敗，不讓每個請求都去等逾時
        if (!await metadata.IsAvailableAsync(ct)) return Reject("OIDC metadata 目前拿不到");

        var trustedTenants = entra.TrustedTenants();
        var parameters = new TokenValidationParameters
        {
            // issuer 與簽章金鑰由 ConfigurationManager 提供：有快取；找不到 kid 時會要求重抓，
            // 但兩次重抓至少隔 RefreshInterval（5 分鐘），亂填 kid 也不會讓每個請求都去抓 JWKS
            ConfigurationManager = metadata.Manager,
            ValidAudience = entra.Audience,
            IssuerValidatorUsingConfiguration = (issuer, token, _, configuration) =>
                EntraIssuer.IsTrusted(issuer: issuer, tokenTenantId: TenantOf(token), metadataIssuer: configuration?.Issuer, trustedTenants: trustedTenants)
                    ? issuer
                    : throw new SecurityTokenInvalidIssuerException("issuer 不是信任的 Entra 租用戶"),
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ClockSkew = ClockSkew,
            // Entra 的 ID token 是 RS256；明確限制演算法，擋掉 alg=none 或改成 HS256 拿公鑰當密鑰的攻擊
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidTypes = ["JWT"],
        };
        // 簽章金鑰本身也要屬於這個 issuer：Entra 的 JWKS 每把金鑰都帶 issuer，跟 token 的 iss 對不上就不收。
        // Storm-0558（2023）就是拿一把不該能簽公司帳號 token 的金鑰簽出能被接受的 token，Microsoft 之後建議加這道檢查
        parameters.EnableAadSigningKeyIssuerValidation();

        TokenValidationResult result;
        try
        {
            result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, parameters);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "驗證 Entra ID token 時發生錯誤");
            return null;
        }

        // 原因只寫 log 給維運查（例如 aud 對不上是設定錯）；IdentityModel 預設會把訊息裡的 token 內容遮掉
        if (!result.IsValid)
            return Reject($"{result.Exception?.GetType().Name} {result.Exception?.Message}");

        var claims = result.ClaimsIdentity;
        var rejection = IdTokenRejection(claims, now: clock.GetUtcNow());
        if (rejection is not null) return Reject(rejection);

        ExternalIdentity identity;
        try
        {
            identity = ExternalIdentity.FromEntra(
                tenantId: claims.FindFirst(TenantClaim)?.Value,
                objectId: claims.FindFirst("oid")?.Value,
                name: claims.FindFirst("name")?.Value,
                preferredUsername: claims.FindFirst("preferred_username")?.Value,
                roles: claims.FindAll("roles").Select(c => c.Value));
        }
        catch (DomainException e)
        {
            return Reject(e.Message);
        }

        // 最後才作廢 nonce：前面任何一關沒過，這個 nonce 都還能讓本人重試；也讓偽造的 token 沒辦法拿別人的 nonce 去佔用
        return nonces.TryConsume(claims.FindFirst("nonce")?.Value) ? identity : Reject("nonce 不是本系統發的、已過期或已經用過");
    }

    private ExternalIdentity? Reject(string reason)
    {
        logger.LogInformation("Entra ID token 驗證失敗：{Reason}", reason);
        return null;
    }

    private static string? TenantOf(SecurityToken token) =>
        token is JsonWebToken jwt && jwt.TryGetPayloadValue<string>(TenantClaim, out var tid) ? tid : null;

    /// <summary>簽章與效期之外，確認這是一張剛簽發的 ID token；是的話回 null，不是的話回原因。</summary>
    private static string? IdTokenRejection(ClaimsIdentity claims, DateTimeOffset now)
    {
        // 同一個應用程式註冊拿到、打給自己 API 的 access token，aud 也可能是 ClientId，只看 aud 擋不住
        var accessTokenClaim = AccessTokenClaims.FirstOrDefault(type => claims.HasClaim(c => c.Type == type));
        if (accessTokenClaim is not null) return $"帶有 {accessTokenClaim}，不是 ID token";
        // 正面訊號：ID token 一定帶著我們發給 MSAL 的 nonce；access token 沒有
        if (string.IsNullOrEmpty(claims.FindFirst("nonce")?.Value)) return "沒有 nonce";

        if (!long.TryParse(claims.FindFirst("iat")?.Value, out var iat)) return "沒有 iat";
        var age = now - DateTimeOffset.FromUnixTimeSeconds(iat);
        return age > MaxIdTokenAge + ClockSkew ? $"簽發已經 {age.TotalMinutes:0} 分鐘，超過 {MaxIdTokenAge.TotalMinutes:0} 分鐘" : null;
    }
}

/// <summary>
/// 包住 OIDC metadata 的 ConfigurationManager，處理「Microsoft 連不上」：
/// ConfigurationManager 在還沒成功抓過的時候，每個呼叫都會重新去抓（每次等到逾時），
/// 這裡讓同一時間只有一個請求在抓，失敗後冷卻一段時間，期間直接回「拿不到」。
/// 抓到過一次之後，Microsoft 掛掉時 ConfigurationManager 會繼續用快取的那份。
/// </summary>
public sealed class EntraMetadata(BaseConfigurationManager manager, TimeProvider clock, ILogger<EntraMetadata> logger)
{
    public static readonly TimeSpan FailureCooldown = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    public const string HttpClientName = "EntraMetadata";

    private readonly Lock _gate = new();
    private Task? _inflight;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;

    /// <summary>ConfigurationManager&lt;OpenIdConnectConfiguration&gt;（正式）或 StaticConfigurationManager（測試）。</summary>
    public BaseConfigurationManager Manager => manager;

    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        Task fetch;
        lock (_gate)
        {
            if (clock.GetUtcNow() < _retryAfter) return false;
            // 已經有人在抓就一起等；FetchAsync 可能同步就結束（例如 HTTP 立刻失敗），所以看 IsCompleted 而不是在結束時清掉
            if (_inflight is null || _inflight.IsCompleted) _inflight = FetchAsync();
            fetch = _inflight;
        }

        try
        {
            await fetch.WaitAsync(ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 原因 FetchAsync 已經記過
            return false;
        }
    }

    private async Task FetchAsync()
    {
        try
        {
            // 不帶請求的 CancellationToken：這次抓取是大家共用的，不因為第一個請求斷線就中止
            await manager.GetBaseConfigurationAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            lock (_gate) _retryAfter = clock.GetUtcNow() + FailureCooldown;
            logger.LogWarning(e, "抓不到 Entra 的 OIDC metadata，{Seconds} 秒內的 Microsoft 登入直接失敗", FailureCooldown.TotalSeconds);
            throw;
        }
    }
}

/// <summary>Entra 的 issuer 規則。單一租用戶時 metadata 的 issuer 就是固定字串；多租用戶時是帶 <c>{tenantid}</c> 的範本。</summary>
public static class EntraIssuer
{
    private const string TenantPlaceholder = "{tenantid}";

    /// <summary>
    /// 把 token 自己的 tid 代進範本，結果必須跟 token 的 iss 一模一樣，而且 tid 在允許清單裡。
    /// 兩個條件缺一不可：只比範本的話，任何租用戶簽的 token 都會過；只看 tid 的話，tid 與 iss 不一致的 token 也會過。
    /// </summary>
    public static bool IsTrusted(string issuer, string? tokenTenantId, string? metadataIssuer, IReadOnlyCollection<string> trustedTenants)
    {
        if (string.IsNullOrEmpty(metadataIssuer) || !Guid.TryParse(tokenTenantId, out var tid)) return false;
        var tenant = tid.ToString("D");
        // 個人帳號的租用戶誰都能申請；設定檢查已經不讓它進允許清單，這裡再擋一次
        if (tenant == EntraOptions.ConsumerTenantId) return false;
        if (!trustedTenants.Contains(tenant, StringComparer.OrdinalIgnoreCase)) return false;
        return string.Equals(issuer, metadataIssuer.Replace(TenantPlaceholder, tenant, StringComparison.OrdinalIgnoreCase), StringComparison.Ordinal);
    }
}
