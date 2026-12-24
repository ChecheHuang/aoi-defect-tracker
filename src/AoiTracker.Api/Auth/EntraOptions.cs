using AoiTracker.Domain.Auth;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Auth;

/// <summary>Microsoft Entra ID 單一登入。沒設定 ClientId 就停用，只剩帳號密碼登入。</summary>
public sealed class EntraOptions
{
    public const string Section = "Entra";

    // 多租用戶只開 organizations（公司與學校帳號）：OIDC metadata 的 issuer 是帶 {tenantid} 的範本，要用 token 裡的 tid 代進去比對。
    // common 還會收 Microsoft 個人帳號，consumers 只收個人帳號，兩個都不支援
    private const string MultiTenantAlias = "organizations";
    private static readonly string[] ConsumerAliases = ["common", "consumers"];

    /// <summary>Microsoft 個人帳號（outlook.com、hotmail…）共用的租用戶 ID。任何人都能自己申請，不能列進允許清單。</summary>
    public const string ConsumerTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>應用程式註冊的「應用程式（用戶端）識別碼」。ID token 的 aud 必須是它。</summary>
    public string? ClientId { get; set; }

    /// <summary>單一租用戶填租用戶 ID（GUID）；多個租用戶填 <c>organizations</c>，並在 AllowedTenantIds 列出允許的租用戶。</summary>
    public string? TenantId { get; set; }

    /// <summary>多租用戶時允許登入的租用戶 ID，逗號分隔。</summary>
    public string? AllowedTenantIds { get; set; }

    /// <summary>
    /// 多租用戶時，哪一個租用戶的 App Roles 與 oid 對照表可以採信（自己公司的租用戶，必須在 AllowedTenantIds 裡）。
    /// 不設的話多租用戶時所有人都是檢視者。單一租用戶時不用設：主租用戶就是 TenantId。
    /// </summary>
    public string? HomeTenantId { get; set; }

    /// <summary>App Role → 本系統角色，例如 <c>AOI.QA=Qa</c>。對不上的都是檢視者。</summary>
    public string RoleMap { get; set; } = EntraRoleMap.Default;

    /// <summary>個別使用者的 oid → 本系統角色，例如 <c>{oid}=Qa</c>；token 裡沒有對得上的 App Role 時才看。可以不設。</summary>
    public string? ObjectIdRoles { get; set; }

    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    public bool IsEnabled => !string.IsNullOrWhiteSpace(ClientId);

    public bool IsMultiTenant => string.Equals(TenantId?.Trim(), MultiTenantAlias, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ID token 的 aud 是小寫、沒有空白的 GUID；設定裡寫成大寫或多了空白，ValidateOnStart 會過（Guid 解析得出來），
    /// 逐字比對 aud 卻永遠失敗。驗證與 /api/auth/config 都用這個正規化過的值。
    /// </summary>
    public string? Audience => Guid.TryParse(ClientId, out var clientId) ? clientId.ToString("D") : null;

    /// <summary>給前端 MSAL 用的 authority（不含 /v2.0）。</summary>
    public string Authority => $"{Instance.TrimEnd('/')}/{TenantId?.Trim()}";

    public string MetadataAddress => $"{Authority}/v2.0/.well-known/openid-configuration";

    /// <summary>允許登入的租用戶（小寫 GUID）。單一租用戶就是 TenantId 自己。</summary>
    public IReadOnlyList<string> TrustedTenants() =>
        (IsMultiTenant ? AllowedTenantIds ?? "" : TenantId ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Guid.TryParse(t, out var g) ? g.ToString("D") : t)
            .ToList();

    /// <summary>採信角色的租用戶（小寫 GUID）：單一租用戶是 TenantId，多租用戶是 HomeTenantId；沒有就是 null（大家都是檢視者）。</summary>
    public string? RoleTenantId()
    {
        var text = IsMultiTenant ? HomeTenantId : TenantId;
        return Guid.TryParse(text, out var tenant) ? tenant.ToString("D") : null;
    }

    /// <summary>不合理的設定列出原因；停用時不檢查其他欄位。</summary>
    public IReadOnlyList<string> Problems()
    {
        if (!IsEnabled) return [];
        return new (bool IsBad, string Reason)[]
            {
                (!Guid.TryParse(ClientId, out _), "Entra:ClientId 必須是 GUID（應用程式註冊的用戶端識別碼）"),
                (!IsMultiTenant && !Guid.TryParse(TenantId, out _), "Entra:TenantId 必須是租用戶 ID（GUID），多租用戶填 organizations（不支援 common、consumers）"),
                (IsMultiTenant && (TrustedTenants().Count == 0 || TrustedTenants().Any(t => !Guid.TryParse(t, out _))),
                    "多租用戶時 Entra:AllowedTenantIds 必須列出允許的租用戶 ID（GUID，逗號分隔）：任何人都能免費自建一個租用戶，不限制的話等於誰都能登入，還能替自己指派 App Role"),
                (TrustedTenants().Contains(ConsumerTenantId) || string.Equals(TenantId?.Trim(), ConsumerTenantId, StringComparison.OrdinalIgnoreCase) || ConsumerAliases.Contains(TenantId?.Trim(), StringComparer.OrdinalIgnoreCase),
                    $"不接受 Microsoft 個人帳號（{ConsumerTenantId}、common、consumers）：任何人都能申請個人帳號"),
                (!string.IsNullOrWhiteSpace(HomeTenantId) && !IsMultiTenant,
                    "Entra:HomeTenantId 只在多租用戶（organizations）時使用；單一租用戶的主租用戶就是 Entra:TenantId"),
                (!string.IsNullOrWhiteSpace(HomeTenantId) && IsMultiTenant && (RoleTenantId() is not { } home || !TrustedTenants().Contains(home)),
                    "Entra:HomeTenantId 必須是 Entra:AllowedTenantIds 裡的其中一個租用戶 ID（GUID）"),
                (!Uri.TryCreate(Instance, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps, "Entra:Instance 必須是 https 開頭的完整網址"),
            }
            .Where(c => c.IsBad)
            .Select(c => c.Reason)
            .Concat(EntraRoleMap.Problems(RoleMap).Select(p => $"Entra:RoleMap：{p}"))
            .Concat(EntraObjectIdRoles.Problems(ObjectIdRoles).Select(p => $"Entra:ObjectIdRoles：{p}"))
            .ToList();
    }
}

/// <summary>啟動時檢查 Entra 設定，錯的話把每個原因都列出來（ValidateOnStart 會讓 API 起不來）。</summary>
public sealed class EntraOptionsValidator : IValidateOptions<EntraOptions>
{
    public ValidateOptionsResult Validate(string? name, EntraOptions options)
    {
        var problems = options.Problems();
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
