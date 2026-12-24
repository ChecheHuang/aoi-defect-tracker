using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace AoiTracker.Api.Auth;

/// <summary>
/// Microsoft 登入用的 nonce：後端發、前端交給 MSAL 帶去 Entra，Entra 原樣寫進 ID token，後端換 token 時比對並作廢。
/// 一個 ID token 只能換一次本系統的 token，外流的 ID token 不能重放。
/// 格式是 <c>{隨機 id}.{到期 Unix 秒}.{HMAC}</c>：發出去不用記，驗的時候重算 HMAC 就知道是不是自己發的；
/// 只有「用過的」要記到過期為止（單一實例的記憶體，見 design.md〈多個 API 實例〉）。
/// </summary>
public sealed class LoginNonces
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private const int RandomBytes = 32;
    private const int PartCount = 3;

    private readonly byte[] _key;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new();

    public LoginNonces(SymmetricSecurityKey signingKey, TimeProvider clock)
    {
        // 從簽 JWT 的金鑰導出專用的子金鑰：同一把金鑰不拿來做兩件事，nonce 的 HMAC 不能拿去冒充 JWT 簽章
        _key = HMACSHA256.HashData(signingKey.Key, "aoi-entra-login-nonce"u8);
        _clock = clock;
    }

    public string Issue()
    {
        var id = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(RandomBytes));
        var expires = (_clock.GetUtcNow() + Lifetime).ToUnixTimeSeconds();
        var payload = $"{id}.{expires}";
        return $"{payload}.{Mac(payload)}";
    }

    /// <summary>是自己發的、還沒過期、也還沒用過，才回 true，並且記成用過。</summary>
    public bool TryConsume(string? nonce)
    {
        var parts = (nonce ?? "").Split('.');
        if (parts.Length != PartCount || !long.TryParse(parts[1], out var expiresUnix)) return false;

        var expected = Encoding.ASCII.GetBytes(Mac($"{parts[0]}.{parts[1]}"));
        if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(parts[2]))) return false;

        var now = _clock.GetUtcNow();
        var expires = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
        if (expires <= now) return false;

        ForgetExpired(now);
        return _used.TryAdd(parts[0], expires);
    }

    private void ForgetExpired(DateTimeOffset now)
    {
        foreach (var (id, expires) in _used)
            if (expires <= now) _used.TryRemove(id, out _);
    }

    private string Mac(string payload) => Base64UrlEncoder.Encode(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload)));
}
