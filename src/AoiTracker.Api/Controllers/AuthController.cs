using AoiTracker.Api.Auth;
using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(AoiDbContext db, TokenIssuer tokens) : ControllerBase
{
    public sealed record LoginRequest(string Username, string Password);

    public sealed record LoginResponse(string Token, string Username, string DisplayName, UserRole Role);

    public sealed record CurrentUser(string Username, string DisplayName, UserRole Role);

    private static readonly PasswordHasher<AppUser> Hasher = new();

    // 帳號不存在時也拿這個雜湊比對一次，回應時間才不會洩漏「這個帳號存不存在」
    private const string HashForUnknownUser = "AQAAAAIAAYagAAAAEP5en8ar8ATz/3cOeBNpu3UUYIfskxYfXYWnbjTcbJY890z69dL5iQqVes+gJDcCyw==";

    /// <summary>用帳號密碼換 token。之後的請求帶 Authorization: Bearer。</summary>
    [AllowAnonymous]
    [HttpPost("login")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        // 帳號一律小寫：SQL Server 預設不分大小寫、Oracle 分，不先統一的話兩邊行為會不同
        var username = request.Username.Trim().ToLowerInvariant();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Username == username, ct);
        var verdict = Hasher.VerifyHashedPassword(user!, user?.PasswordHash ?? HashForUnknownUser, request.Password);
        if (user is null || verdict == PasswordVerificationResult.Failed)
            return Problem(title: "帳號或密碼不正確", statusCode: StatusCodes.Status401Unauthorized);

        return new LoginResponse(tokens.Issue(user), user.Username, user.DisplayName, user.Role);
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
