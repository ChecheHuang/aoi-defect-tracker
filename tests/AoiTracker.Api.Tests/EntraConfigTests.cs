using AoiTracker.Api.Auth;

namespace AoiTracker.Api.Tests;

/// <summary>Entra 的 issuer 規則與設定檢查：純函式，不用起 API。</summary>
public sealed class EntraConfigTests
{
    private const string TenantA = "72f988bf-0000-4000-8000-000000000001";
    private const string TenantB = "72f988bf-0000-4000-8000-000000000002";
    private const string Template = "https://login.microsoftonline.com/{tenantid}/v2.0";
    private static string Issuer(string tenant) => $"https://login.microsoftonline.com/{tenant}/v2.0";

    [Fact]
    public void 單一租用戶_issuer完全相同且tid是設定的租用戶才信任()
    {
        Assert.True(EntraIssuer.IsTrusted(issuer: Issuer(TenantA), tokenTenantId: TenantA, metadataIssuer: Issuer(TenantA), trustedTenants: [TenantA]));
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(TenantA) + "/", tokenTenantId: TenantA, metadataIssuer: Issuer(TenantA), trustedTenants: [TenantA]));
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(TenantA), tokenTenantId: TenantB, metadataIssuer: Issuer(TenantA), trustedTenants: [TenantA]));
    }

    [Fact]
    public void 多租用戶_用token的tid代入範本_而且要在允許清單()
    {
        Assert.True(EntraIssuer.IsTrusted(issuer: Issuer(TenantB), tokenTenantId: TenantB, metadataIssuer: Template, trustedTenants: [TenantA, TenantB]));
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(TenantB), tokenTenantId: TenantB, metadataIssuer: Template, trustedTenants: [TenantA]));
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(TenantB), tokenTenantId: TenantA, metadataIssuer: Template, trustedTenants: [TenantA, TenantB]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    public void 沒有tid或格式不對_不信任(string? tid)
    {
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(TenantA), tokenTenantId: tid, metadataIssuer: Template, trustedTenants: [TenantA]));
    }

    [Fact]
    public void 沒設定ClientId_停用_其他欄位不檢查()
    {
        var options = new EntraOptions { ClientId = "", TenantId = "亂填", RoleMap = "" };

        Assert.False(options.IsEnabled);
        Assert.Empty(options.Problems());
    }

    [Fact]
    public void 單一租用戶設定正確_沒有問題_信任的租用戶就是自己()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = TenantA.ToUpperInvariant() };

        Assert.Empty(options.Problems());
        Assert.Equal([TenantA], options.TrustedTenants());
        Assert.Equal($"https://login.microsoftonline.com/{TenantA.ToUpperInvariant()}/v2.0/.well-known/openid-configuration", options.MetadataAddress);
    }

    [Fact]
    public void 多租用戶沒列出允許的租用戶_啟動要擋下()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = "organizations" };

        Assert.Contains(options.Problems(), p => p.Contains("AllowedTenantIds"));
    }

    [Fact]
    public void 多租用戶列出允許的租用戶_沒有問題()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = "organizations", AllowedTenantIds = $"{TenantA}, {TenantB}" };

        Assert.Empty(options.Problems());
        Assert.Equal([TenantA, TenantB], options.TrustedTenants());
    }

    [Theory]
    [InlineData("not-a-guid", TenantA, "https://login.microsoftonline.com/", "Entra:ClientId")]
    [InlineData("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "", "https://login.microsoftonline.com/", "Entra:TenantId")]
    [InlineData("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", TenantA, "http://login.microsoftonline.com/", "Entra:Instance")]
    public void 設定錯誤_列出是哪個欄位(string clientId, string tenantId, string instance, string field)
    {
        var options = new EntraOptions { ClientId = clientId, TenantId = tenantId, Instance = instance };

        Assert.Contains(options.Problems(), p => p.Contains(field));
    }

    [Theory]
    [InlineData("organizations", EntraOptions.ConsumerTenantId)]
    [InlineData(EntraOptions.ConsumerTenantId, null)]
    [InlineData("consumers", null)]
    [InlineData("common", null)]
    [InlineData("COMMON", null)]
    public void 個人帳號的租用戶_不能設定(string tenantId, string? allowed)
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = tenantId, AllowedTenantIds = allowed };

        Assert.Contains(options.Problems(), p => p.Contains("個人帳號"));
    }

    [Fact]
    public void 個人帳號的租用戶_就算設定被繞過也不信任()
    {
        Assert.False(EntraIssuer.IsTrusted(issuer: Issuer(EntraOptions.ConsumerTenantId), tokenTenantId: EntraOptions.ConsumerTenantId,
            metadataIssuer: Template, trustedTenants: [EntraOptions.ConsumerTenantId]));
    }

    [Fact]
    public void oid角色對照表寫成email_啟動要擋下()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = TenantA, ObjectIdRoles = "ming@contoso.com=Qa" };

        Assert.Contains(options.Problems(), p => p.Contains("Entra:ObjectIdRoles"));
    }

    [Theory]
    [InlineData("0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0")]
    [InlineData("  0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0 ")]
    [InlineData("{0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0}")]
    public void ClientId非標準寫法_正規化成小寫GUID當aud(string clientId)
    {
        var options = new EntraOptions { ClientId = clientId, TenantId = TenantA };

        Assert.Empty(options.Problems());
        Assert.Equal("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", options.Audience);
    }

    [Fact]
    public void 單一租用戶_主租用戶就是TenantId()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = TenantA.ToUpperInvariant() };

        Assert.Equal(TenantA, options.RoleTenantId());
    }

    [Fact]
    public void 多租用戶沒設HomeTenantId_沒有主租用戶()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = "organizations", AllowedTenantIds = $"{TenantA},{TenantB}" };

        Assert.Empty(options.Problems());
        Assert.Null(options.RoleTenantId());
    }

    [Fact]
    public void 多租用戶的HomeTenantId要在允許清單裡()
    {
        var inList = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = "organizations", AllowedTenantIds = TenantA, HomeTenantId = TenantA };
        var notInList = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = "organizations", AllowedTenantIds = TenantA, HomeTenantId = TenantB };

        Assert.Empty(inList.Problems());
        Assert.Equal(TenantA, inList.RoleTenantId());
        Assert.Contains(notInList.Problems(), p => p.Contains("Entra:HomeTenantId"));
    }

    [Fact]
    public void 單一租用戶設HomeTenantId_啟動要擋下()
    {
        var options = new EntraOptions { ClientId = Guid.NewGuid().ToString(), TenantId = TenantA, HomeTenantId = TenantA };

        Assert.Contains(options.Problems(), p => p.Contains("Entra:HomeTenantId"));
    }
}
