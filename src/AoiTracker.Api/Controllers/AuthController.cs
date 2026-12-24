using AoiTracker.Api.Auth;
using AoiTracker.Domain;
using AoiTracker.Domain.Auth;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(AoiDbContext db, TokenIssuer tokens, IOptions<EntraOptions> entraOptions) : ControllerBase
{
    public sealed record LoginRequest(string Username, string Password);

    public sealed record LoginResponse(string Token, string Username, string DisplayName, UserRole Role);

    public sealed record CurrentUser(string Username, string DisplayName, UserRole Role);

    public sealed record EntraLoginRequest(string IdToken);

    /// <summary>前端 MSAL 需要的設定。停用時 ClientId、Authority 是 null。</summary>
    public sealed record EntraClientConfig(bool Enabled, string? ClientId, string? Authority);

    public sealed record AuthConfig(EntraClientConfig Entra);

    public sealed record LoginNonce(string Nonce);

    // 不分失敗原因（未啟用、簽章、aud、iss、過期…）一律同一句，原因只寫 log
    private const string EntraLoginFailed = "Microsoft 帳號登入失敗";

    private static readonly PasswordHasher<AppUser> Hasher = new();

    // 帳號不存在時也拿這個雜湊比對一次，回應時間才不會洩漏「這個帳號存不存在」
    private const string HashForUnknownUser = "AQAAAAIAAYagAAAAEP5en8ar8ATz/3cOeBNpu3UUYIfskxYfXYWnbjTcbJY890z69dL5iQqVes+gJDcCyw==";

    /// <summary>用帳號密碼換 token。之後的請求帶 Authorization: Bearer。</summary>
    [AllowAnonymous]
    [HttpPost("login")]
    [EnableRateLimiting(LoginRateLimitOptions.PolicyName)]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        // 帳號一律小寫：SQL Server 預設不分大小寫、Oracle 分，不先統一的話兩邊行為會不同
        var username = request.Username.Trim().ToLowerInvariant();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Username == username, ct);
        var verdict = Hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? HashForUnknownUser, request.Password);
        // 用 Microsoft 帳號建立的帳號沒有密碼：也拿替身雜湊比對一次（時間一致），但一律不給登入。
        // 不擋的話，替身雜湊剛好是 viewer 的密碼雜湊，輸入 demo-viewer 就能登入別人的 Microsoft 帳號
        if (user?.PasswordHash is null || verdict == PasswordVerificationResult.Failed)
            return Problem(title: "帳號或密碼不正確", statusCode: StatusCodes.Status401Unauthorized);

        return new LoginResponse(tokens.Issue(user), user.Username, user.DisplayName, user.Role);
    }

    /// <summary>登入頁要不要顯示「使用 Microsoft 帳號登入」，以及 MSAL 的設定。不用登入。</summary>
    [AllowAnonymous]
    [HttpGet("config")]
    public AuthConfig Config()
    {
        var entra = entraOptions.Value;
        return new AuthConfig(entra.IsEnabled
            ? new EntraClientConfig(Enabled: true, ClientId: entra.Audience, Authority: entra.Authority)
            : new EntraClientConfig(Enabled: false, ClientId: null, Authority: null));
    }

    /// <summary>
    /// Microsoft 登入用的一次性 nonce（10 分鐘內有效）。前端交給 MSAL 帶去 Entra，Entra 會寫進 ID token；
    /// 換 token 時比對並作廢，同一張 ID token 不能換第二次。不用登入。
    /// </summary>
    [AllowAnonymous]
    [HttpPost("entra/nonce")]
    [EnableRateLimiting(LoginRateLimitOptions.PolicyName)]
    public ActionResult<LoginNonce> IssueNonce([FromServices] LoginNonces nonces)
    {
        if (!entraOptions.Value.IsEnabled) return NotFound();
        return new LoginNonce(nonces.Issue());
    }

    /// <summary>
    /// 用 Entra 的 ID token 換本系統的 token。第一次登入自動建帳號（預設檢視者），
    /// 角色依 token 的 App Roles（Entra:RoleMap），沒有的話依 oid（Entra:ObjectIdRoles），每次登入重新決定。
    /// </summary>
    [AllowAnonymous]
    [HttpPost("entra")]
    [EnableRateLimiting(LoginRateLimitOptions.PolicyName)]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginResponse>> LoginWithEntra(EntraLoginRequest request, [FromServices] EntraTokenValidator validator, CancellationToken ct)
    {
        var identity = string.IsNullOrWhiteSpace(request.IdToken) ? null : await validator.ValidateAsync(request.IdToken, ct);
        if (identity is null)
            return Problem(title: EntraLoginFailed, statusCode: StatusCodes.Status401Unauthorized);

        var plan = ExternalAccounts.Plan(identity,
            roleMap: EntraRoleMap.Parse(entraOptions.Value.RoleMap),
            objectIdRoles: EntraObjectIdRoles.Parse(entraOptions.Value.ObjectIdRoles),
            roleTenantId: entraOptions.Value.RoleTenantId());
        var user = await SaveExternalUser(identity, plan, ct);
        return new LoginResponse(tokens.Issue(user), user.Username, user.DisplayName, user.Role);
    }

    private Task<AppUser?> FindExternalUser(ExternalIdentity identity, CancellationToken ct) =>
        db.Users.SingleOrDefaultAsync(u =>
            u.ExternalProvider == identity.Provider && u.ExternalTenantId == identity.TenantId && u.ExternalSubject == identity.ObjectId, ct);

    private async Task<AppUser> SaveExternalUser(ExternalIdentity identity, ExternalAccountPlan plan, CancellationToken ct)
    {
        var existing = await FindExternalUser(identity, ct);
        if (existing is not null)
        {
            existing.DisplayName = plan.DisplayName;
            existing.Role = plan.Role;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var created = new AppUser
        {
            Username = plan.Username,
            DisplayName = plan.DisplayName,
            Role = plan.Role,
            PasswordHash = null,
            ExternalProvider = identity.Provider,
            ExternalTenantId = identity.TenantId,
            ExternalSubject = identity.ObjectId,
        };
        db.Users.Add(created);
        try
        {
            await db.SaveChangesAsync(ct);
            return created;
        }
        catch (DbUpdateException)
        {
            // 第一次登入時同一個人開兩個分頁同時登入：兩邊都查到「沒有」，後寫的撞到唯一索引。對方已經建好了，就用那一筆
            // 找不到的話就不是這種情況，原本的錯誤照樣丟出去
            db.ChangeTracker.Clear();
            var winner = await FindExternalUser(identity, ct);
            if (winner is null) throw;
            return winner;
        }
    }

    /// <summary>目前登入的人。前端重新整理後用它確認 token 還有效。</summary>
    [HttpGet("me")]
    public async Task<ActionResult<CurrentUser>> Me(CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Username == User.Identity!.Name, ct);
        if (user is null) return Unauthorized();
        return new CurrentUser(user.Username, user.DisplayName, user.Role);
    }
}
