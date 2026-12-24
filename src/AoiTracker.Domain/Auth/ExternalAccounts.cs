namespace AoiTracker.Domain.Auth;

/// <summary>
/// 外部身分提供者（目前只有 Microsoft Entra ID）驗證過的身分。簽章、iss、aud、效期在外層驗完才建立這個值；
/// 這裡只確認識別欄位的格式，並統一成小寫 GUID：Oracle 的字串比較分大小寫，不統一的話同一個人會被當成兩個帳號。
/// </summary>
public sealed record ExternalIdentity
{
    public const string EntraProvider = "Entra";

    // 跟 APP_USERS.DisplayName 的欄位長度一致
    public const int MaxDisplayNameLength = 50;

    public string Provider { get; }
    /// <summary>租用戶 ID（Entra 的 tid）。</summary>
    public string TenantId { get; }
    /// <summary>使用者在租用戶裡不變的 ID（Entra 的 oid）。不用 email 或 UPN：那兩個可以改名、也可能被重新指派給別人。</summary>
    public string ObjectId { get; }
    public string DisplayName { get; }
    /// <summary>token 裡的 App Roles（Entra 的 roles claim）。</summary>
    public IReadOnlyList<string> Roles { get; }

    private ExternalIdentity(string provider, string tenantId, string objectId, string displayName, IReadOnlyList<string> roles)
    {
        Provider = provider;
        TenantId = tenantId;
        ObjectId = objectId;
        DisplayName = displayName;
        Roles = roles;
    }

    /// <param name="name">token 的 name claim（顯示名稱）。</param>
    /// <param name="preferredUsername">token 的 preferred_username（通常是 UPN 或 email），name 沒有時拿來顯示。</param>
    public static ExternalIdentity FromEntra(string? tenantId, string? objectId, string? name, string? preferredUsername, IEnumerable<string> roles)
    {
        if (!Guid.TryParse(tenantId, out var tid)) throw new DomainException("token 的 tid 不是合法的 GUID");
        if (!Guid.TryParse(objectId, out var oid)) throw new DomainException("token 的 oid 不是合法的 GUID");

        return new ExternalIdentity(
            provider: EntraProvider,
            tenantId: tid.ToString("D"),
            objectId: oid.ToString("D"),
            displayName: PickDisplayName(name: name, preferredUsername: preferredUsername),
            roles: [.. roles.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.Ordinal)]);
    }

    private static string PickDisplayName(string? name, string? preferredUsername)
    {
        var picked = new[] { name, preferredUsername }.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "Microsoft 使用者";
        return picked.Length > MaxDisplayNameLength ? picked[..MaxDisplayNameLength] : picked;
    }
}

/// <summary>角色對照表共用的設定格式：<c>鍵=角色,鍵=角色</c>，角色只能是 Viewer 或 Qa。</summary>
internal static class RoleTableText
{
    private static readonly char[] EntrySeparators = [',', ';'];

    public static IReadOnlyList<(string Entry, string[] Parts)> Entries(string? text) =>
        (text ?? "").Split(EntrySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => (entry, entry.Split('=', StringSplitOptions.TrimEntries)))
            .ToList();

    public static IReadOnlyList<string> Problems(string? text, Func<string, bool> isValidKey, string keyLabel, StringComparer keyComparer)
    {
        var entries = Entries(text);
        var malformed = entries
            .Where(e => e.Parts.Length != 2 || !isValidKey(e.Parts[0]) || !TryParseRole(e.Parts[1], out _))
            .Select(e => $"「{e.Entry}」要寫成 {keyLabel}=Viewer 或 Qa");
        var duplicated = entries
            .Where(e => e.Parts.Length == 2)
            .GroupBy(e => e.Parts[0], keyComparer)
            .Where(g => g.Count() > 1)
            .Select(g => $"「{g.Key}」重複出現");
        return [.. malformed, .. duplicated];
    }

    public static Dictionary<string, UserRole> ToDictionary(string? text, Func<string, string> normalizeKey, StringComparer keyComparer) =>
        Entries(text).ToDictionary(
            e => normalizeKey(e.Parts[0]),
            e => TryParseRole(e.Parts[1], out var role) ? role : throw new InvalidOperationException("Problems 已經檢查過"),
            keyComparer);

    // 只認名稱，不認數字（Enum.TryParse("1") 會成功）
    private static bool TryParseRole(string text, out UserRole role)
    {
        var match = Enum.GetValues<UserRole>().Where(r => r.ToString() == text).ToList();
        role = match.FirstOrDefault();
        return match.Count == 1;
    }
}

/// <summary>
/// Entra App Role 名稱 → 本系統角色的對照表。設定字串格式是 <c>AOI.QA=Qa,AOI.Viewer=Viewer</c>。
/// 只能用 <see cref="Parse"/> 建立，拿到就代表格式正確。
/// </summary>
public sealed record EntraRoleMap
{
    public const string Default = "AOI.QA=Qa";

    private readonly IReadOnlyDictionary<string, UserRole> _map;

    private EntraRoleMap(IReadOnlyDictionary<string, UserRole> map) => _map = map;

    /// <summary>不合格式的項目列出原因；空的代表格式正確。</summary>
    public static IReadOnlyList<string> Problems(string? text) =>
        RoleTableText.Entries(text).Count == 0
            ? ["角色對照表是空的，至少要有一項（例如 AOI.QA=Qa）"]
            : RoleTableText.Problems(text, isValidKey: key => key.Length > 0, keyLabel: "App Role 名稱", keyComparer: StringComparer.Ordinal);

    public static EntraRoleMap Parse(string? text)
    {
        var problems = Problems(text);
        if (problems.Count > 0) throw new ArgumentException($"Entra 角色對照表格式不正確：{string.Join("；", problems)}");
        return new EntraRoleMap(RoleTableText.ToDictionary(text, normalizeKey: key => key, keyComparer: StringComparer.Ordinal));
    }

    /// <summary>
    /// 對得上的 App Role 有多個時取權限最高的；一個都對不上回 null。
    /// App Role 名稱分大小寫：Entra 送來的值就是註冊時寫的字串，不做模糊比對，免得設定打錯字也悄悄生效。
    /// </summary>
    public UserRole? Resolve(IEnumerable<string> roles) =>
        roles.Where(_map.ContainsKey).Select(r => (UserRole?)_map[r]).Max();
}

/// <summary>
/// 個別使用者（Entra 的 oid）→ 本系統角色，給「暫時沒辦法在 Entra 指派 App Role」的少數例外用；可以是空的。
/// 鍵只能是 oid：email、UPN、preferred_username 會改名、會被回收給新人，來賓帳號的 email 是對方組織填的值，都不能拿來做授權。
/// </summary>
public sealed record EntraObjectIdRoles
{
    private readonly IReadOnlyDictionary<string, UserRole> _map;

    private EntraObjectIdRoles(IReadOnlyDictionary<string, UserRole> map) => _map = map;

    public static IReadOnlyList<string> Problems(string? text) =>
        RoleTableText.Problems(text, isValidKey: key => Guid.TryParse(key, out _), keyLabel: "使用者的 oid（GUID）", keyComparer: StringComparer.OrdinalIgnoreCase);

    public static EntraObjectIdRoles Parse(string? text)
    {
        var problems = Problems(text);
        if (problems.Count > 0) throw new ArgumentException($"Entra 使用者角色對照表格式不正確：{string.Join("；", problems)}");
        return new EntraObjectIdRoles(RoleTableText.ToDictionary(text, normalizeKey: key => Guid.Parse(key).ToString("D"), keyComparer: StringComparer.Ordinal));
    }

    public UserRole? Resolve(string objectId) => _map.TryGetValue(objectId, out var role) ? role : null;
}

/// <summary>外部帳號登入後，本系統的帳號要長什麼樣子。</summary>
public sealed record ExternalAccountPlan(string Username, string DisplayName, UserRole Role);

public static class ExternalAccounts
{
    private const string EntraUsernamePrefix = "entra-";

    /// <summary>
    /// 帳號（也是複判紀錄的 ReviewedBy）用 oid 產生、固定不變；顯示名稱與角色每次登入都以 Entra 為準。
    /// 角色：只有來自主租用戶（<paramref name="roleTenantId"/>）的人才看 App Roles 與 oid 對照表——
    /// App Role 是那個租用戶的管理員指派的，別家公司的管理員可以替自己的人指派 AOI.QA，不能採信；
    /// oid 也只在同一個租用戶裡才唯一。主租用戶的人：有對得上的 App Role 就用它（優先），沒有的話看 oid 對照表；
    /// 都沒有、或來自其他租用戶，就是檢視者（最低權限）。在 Entra 拿掉 App Role，下次登入就降成檢視者。
    /// </summary>
    /// <param name="roleTenantId">採信角色的租用戶（小寫 GUID）；null 代表不採信任何租用戶的角色，所有人都是檢視者。</param>
    public static ExternalAccountPlan Plan(ExternalIdentity identity, EntraRoleMap roleMap, EntraObjectIdRoles objectIdRoles, string? roleTenantId) =>
        new(Username: EntraUsernamePrefix + identity.ObjectId,
            DisplayName: identity.DisplayName,
            Role: identity.TenantId == roleTenantId
                ? roleMap.Resolve(identity.Roles) ?? objectIdRoles.Resolve(identity.ObjectId) ?? UserRole.Viewer
                : UserRole.Viewer);
}
