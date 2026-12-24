using AoiTracker.Domain;
using AoiTracker.Domain.Auth;

namespace AoiTracker.Domain.Tests;

public class ExternalAccountsTests
{
    private const string Tenant = "11111111-2222-3333-4444-555555555555";
    private const string Oid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    private static ExternalIdentity Identity(string[]? roles = null, string? name = "王小明", string? preferredUsername = "ming@contoso.com") =>
        ExternalIdentity.FromEntra(tenantId: Tenant, objectId: Oid, name: name, preferredUsername: preferredUsername, roles: roles ?? []);

    private static readonly EntraRoleMap DefaultMap = EntraRoleMap.Parse(EntraRoleMap.Default);
    private static readonly EntraObjectIdRoles NoObjectIds = EntraObjectIdRoles.Parse("");

    private static ExternalAccountPlan Plan(ExternalIdentity identity, EntraObjectIdRoles? objectIdRoles = null) =>
        ExternalAccounts.Plan(identity, DefaultMap, objectIdRoles ?? NoObjectIds, roleTenantId: Tenant);

    [Fact]
    public void 沒有任何App_Role_預設是檢視者()
    {
        var plan = Plan(Identity());

        Assert.Equal(UserRole.Viewer, plan.Role);
    }

    [Fact]
    public void 有對照表裡的App_Role_對應到品管人員()
    {
        Assert.Equal(UserRole.Qa, Plan(Identity(["AOI.QA"])).Role);
    }

    [Fact]
    public void App_Role_名稱分大小寫_對不上的當成沒有()
    {
        Assert.Equal(UserRole.Viewer, Plan(Identity(["aoi.qa", "Other.Role"])).Role);
    }

    [Fact]
    public void 同時有多個App_Role_取權限最高的()
    {
        var map = EntraRoleMap.Parse("AOI.Viewer=Viewer, AOI.QA=Qa");

        Assert.Equal(UserRole.Qa, map.Resolve(["AOI.Viewer", "AOI.QA"]));
        Assert.Equal(UserRole.Viewer, map.Resolve(["AOI.Viewer"]));
        Assert.Null(map.Resolve(["Other.Role"]));
    }

    [Fact]
    public void 沒有App_Role時看oid對照表_oid大小寫不影響()
    {
        var objectIds = EntraObjectIdRoles.Parse($"{Oid.ToUpperInvariant()}=Qa");

        Assert.Equal(UserRole.Qa, Plan(Identity(), objectIds).Role);
    }

    [Fact]
    public void App_Role_優先於oid對照表()
    {
        var map = EntraRoleMap.Parse("AOI.QA=Qa,AOI.Viewer=Viewer");
        var objectIds = EntraObjectIdRoles.Parse($"{Oid}=Qa");

        Assert.Equal(UserRole.Viewer, ExternalAccounts.Plan(Identity(["AOI.Viewer"]), map, objectIds, roleTenantId: Tenant).Role);
    }

    [Fact]
    public void 別人的oid在對照表裡_不影響這個人()
    {
        var objectIds = EntraObjectIdRoles.Parse($"{Guid.NewGuid()}=Qa");

        Assert.Equal(UserRole.Viewer, Plan(Identity(), objectIds).Role);
    }

    [Theory]
    [InlineData("ming@contoso.com=Qa")]
    [InlineData("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee=Admin")]
    [InlineData("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee=Qa,AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE=Viewer")]
    public void oid對照表只收GUID_不收email_不能重複(string text)
    {
        Assert.NotEmpty(EntraObjectIdRoles.Problems(text));
    }

    [Fact]
    public void oid對照表可以是空的()
    {
        Assert.Empty(EntraObjectIdRoles.Problems(""));
        Assert.Empty(EntraObjectIdRoles.Problems(null));
    }

    [Fact]
    public void 帳號用oid產生_小寫GUID_長度放得進複判人員欄位()
    {
        var identity = ExternalIdentity.FromEntra(tenantId: Tenant.ToUpperInvariant(), objectId: Oid.ToUpperInvariant(), name: "王小明", preferredUsername: null, roles: []);

        var plan = Plan(identity);

        Assert.Equal($"entra-{Oid}", plan.Username);
        Assert.Equal(Tenant, identity.TenantId);
        Assert.True(plan.Username.Length <= 50);
    }

    [Theory]
    [InlineData("王小明", "ming@contoso.com", "王小明")]
    [InlineData(null, "ming@contoso.com", "ming@contoso.com")]
    [InlineData("  ", "", "Microsoft 使用者")]
    public void 顯示名稱依序取name_preferred_username_都沒有用預設(string? name, string? preferredUsername, string expected)
    {
        Assert.Equal(expected, Identity(name: name, preferredUsername: preferredUsername).DisplayName);
    }

    [Fact]
    public void 顯示名稱太長_截到欄位長度()
    {
        Assert.Equal(ExternalIdentity.MaxDisplayNameLength, Identity(name: new string('名', 80)).DisplayName.Length);
    }

    [Theory]
    [InlineData(null, Oid)]
    [InlineData(Tenant, "")]
    [InlineData("not-a-guid", Oid)]
    public void tid或oid不是GUID_不建立身分(string? tid, string oid)
    {
        Assert.Throws<DomainException>(() => ExternalIdentity.FromEntra(tenantId: tid, objectId: oid, name: "x", preferredUsername: null, roles: []));
    }

    [Theory]
    [InlineData("AOI.QA=Qa")]
    [InlineData("AOI.QA=Qa, AOI.Viewer=Viewer")]
    [InlineData("AOI.QA = Qa ; AOI.Viewer=Viewer")]
    public void 角色對照表格式正確(string text)
    {
        Assert.Empty(EntraRoleMap.Problems(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("AOI.QA")]
    [InlineData("AOI.QA=Admin")]
    [InlineData("AOI.QA=1")]
    [InlineData("=Qa")]
    [InlineData("AOI.QA=Qa,AOI.QA=Viewer")]
    public void 角色對照表格式錯誤_列出原因_Parse丟例外(string? text)
    {
        Assert.NotEmpty(EntraRoleMap.Problems(text));
        Assert.Throws<ArgumentException>(() => EntraRoleMap.Parse(text));
    }

    private const string OtherTenant = "99999999-2222-3333-4444-555555555555";

    private static ExternalIdentity FromTenant(string tenant, string[] roles) =>
        ExternalIdentity.FromEntra(tenantId: tenant, objectId: Oid, name: "外部的人", preferredUsername: null, roles: roles);

    [Fact]
    public void 主租用戶的人_App_Role照常採信()
    {
        var plan = ExternalAccounts.Plan(FromTenant(Tenant, ["AOI.QA"]), DefaultMap, NoObjectIds, roleTenantId: Tenant);

        Assert.Equal(UserRole.Qa, plan.Role);
    }

    [Fact]
    public void 其他租用戶的人帶著AOI_QA_仍是檢視者()
    {
        // App Role 是對方租用戶的管理員指派的，不能決定誰是我們的品管
        var plan = ExternalAccounts.Plan(FromTenant(OtherTenant, ["AOI.QA"]), DefaultMap, NoObjectIds, roleTenantId: Tenant);

        Assert.Equal(UserRole.Viewer, plan.Role);
    }

    [Fact]
    public void 其他租用戶的人oid剛好在對照表裡_仍是檢視者()
    {
        // oid 只在同一個租用戶裡唯一
        var plan = ExternalAccounts.Plan(FromTenant(OtherTenant, []), DefaultMap, EntraObjectIdRoles.Parse($"{Oid}=Qa"), roleTenantId: Tenant);

        Assert.Equal(UserRole.Viewer, plan.Role);
    }

    [Fact]
    public void 沒有主租用戶_所有人都是檢視者()
    {
        var plan = ExternalAccounts.Plan(FromTenant(Tenant, ["AOI.QA"]), DefaultMap, EntraObjectIdRoles.Parse($"{Oid}=Qa"), roleTenantId: null);

        Assert.Equal(UserRole.Viewer, plan.Role);
    }
}
