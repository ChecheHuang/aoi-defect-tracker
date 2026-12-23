using System.Security.Claims;
using System.Text;
using AoiTracker.Domain;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AoiTracker.Api.Auth;

public static class AuthClaims
{
    public const string Username = "sub";
    public const string Role = "role";
}

public sealed class TokenIssuer(SymmetricSecurityKey key, TimeProvider clock)
{
    // 一個班別的長度；過期就重新登入，沒有做 refresh token
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    // HS256 的金鑰至少要 256 bits，太短的金鑰可以被暴力猜出來
    private const int MinKeyBytes = 32;

    public static SymmetricSecurityKey CreateKey(string? signingKey)
    {
        var bytes = Encoding.UTF8.GetBytes(signingKey ?? "");
        if (bytes.Length < MinKeyBytes)
            throw new InvalidOperationException($"Auth:SigningKey 必須設定且至少 {MinKeyBytes} 個字元（本機用 dotnet user-secrets 設定，見 README）");
        return new SymmetricSecurityKey(bytes);
    }

    public string Issue(AppUser user)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity([
                new Claim(AuthClaims.Username, user.Username),
                new Claim(AuthClaims.Role, user.Role.ToString()),
            ]),
            IssuedAt = now,
            NotBefore = now,
            Expires = now + Lifetime,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        });
    }
}
