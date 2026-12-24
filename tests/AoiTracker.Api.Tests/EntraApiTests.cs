using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AoiTracker.Api.Auth;
using AoiTracker.Domain;
using AoiTracker.Domain.Auth;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 測試用的假 Entra：本地產生的 RSA 金鑰簽 ID token，OIDC metadata 用 StaticConfigurationManager 直接給，
/// 不連 Microsoft。正式環境是 ConfigurationManager 從 login.microsoftonline.com 抓同樣的東西。
/// </summary>
public static class FakeEntra
{
    public const string ClientId = "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
    public const string TenantId = "72f988bf-0000-4000-8000-000000000001";
    public const string OtherTenantId = "72f988bf-0000-4000-8000-000000000002";
    public const string IssuerTemplate = "https://login.microsoftonline.com/{tenantid}/v2.0";
    private const string KeyId = "test-signing-key";

    public static string IssuerOf(string tenantId) => IssuerTemplate.Replace("{tenantid}", tenantId);

    public static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = KeyId };

    // 同一個 kid、不同的金鑰：模擬偽造的簽章
    public static readonly RsaSecurityKey ForgedKey = new(RSA.Create(2048)) { KeyId = KeyId };

    public static BaseConfigurationManager Metadata(string issuer)
    {
        var configuration = new OpenIdConnectConfiguration { Issuer = issuer };
        // 只放公鑰，跟真的 JWKS 一樣
        configuration.SigningKeys.Add(new RsaSecurityKey(SigningKey.Rsa.ExportParameters(includePrivateParameters: false)) { KeyId = KeyId });
        return new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
    }

    /// <summary>JWKS 格式的公鑰（給假的 OIDC 端點回）。</summary>
    /// <param name="keyIssuer">Entra 的 JWKS 每把金鑰都帶 issuer（多租用戶的金鑰是 {tenantid} 範本）。</param>
    public static string Jwks(string keyIssuer = IssuerTemplate)
    {
        var p = SigningKey.Rsa.ExportParameters(includePrivateParameters: false);
        return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", use = "sig", kid = KeyId, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent), issuer = keyIssuer } } });
    }

    /// <param name="nonce">本系統發的 nonce；null 代表 token 裡沒有 nonce claim。</param>
    public static string IdToken(
        string? nonce,
        string oid,
        string tenantId = TenantId,
        string? issuer = null,
        string audience = ClientId,
        string[]? roles = null,
        string name = "王小明",
        DateTime? issuedAt = null,
        DateTime? expires = null,
        RsaSecurityKey? key = null,
        IDictionary<string, object>? extraClaims = null,
        SigningCredentials? signingCredentials = null)
    {
        var iat = issuedAt ?? DateTime.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["tid"] = tenantId,
            ["oid"] = oid,
            ["sub"] = $"pairwise-{oid}",
            ["name"] = name,
            ["preferred_username"] = "ming@contoso.com",
            ["ver"] = "2.0",
        };
        if (roles is not null) claims["roles"] = roles;
        if (nonce is not null) claims["nonce"] = nonce;
        foreach (var (k, v) in extraClaims ?? new Dictionary<string, object>()) claims[k] = v;

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? IssuerOf(tenantId),
            Audience = audience,
            IssuedAt = iat,
            NotBefore = iat,
            Expires = expires ?? iat.AddHours(1),
            Claims = claims,
            SigningCredentials = signingCredentials ?? new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }
}

[Collection(ApiCollection.Name)]
public sealed class EntraApiTests(ApiFixture fixture) : IAsyncLifetime
{
    private const string FailedTitle = "Microsoft 帳號登入失敗";

    private WebApplicationFactory<Program> _factory = null!;

    private WebApplicationFactory<Program> EntraFactory(Action<EntraOptions> configure, string metadataIssuer) =>
        fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.Configure(configure);
            services.AddSingleton(FakeEntra.Metadata(metadataIssuer));
            ApiFixture.RemoveBackgroundWorkers(services);
        }));

    public Task InitializeAsync()
    {
        _factory = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = FakeEntra.TenantId;
            o.RoleMap = "AOI.QA=Qa";
        }, metadataIssuer: FakeEntra.IssuerOf(FakeEntra.TenantId));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private static string NewOid() => Guid.NewGuid().ToString();

    private static async Task<HttpResponseMessage> SignIn(WebApplicationFactory<Program> factory, string idToken) =>
        await factory.CreateClient().PostAsJsonAsync("/api/auth/entra", new { idToken });

    /// <summary>照前端的流程：先拿 nonce，簽進 ID token，再換本系統的 token。</summary>
    private static async Task<HttpResponseMessage> SignIn(WebApplicationFactory<Program> factory, Func<string, string> idTokenWithNonce) =>
        await SignIn(factory, idTokenWithNonce(await Nonce(factory)));

    private static async Task<string> Nonce(WebApplicationFactory<Program> factory)
    {
        var response = await factory.CreateClient().PostAsync("/api/auth/entra/nonce", null);
        response.EnsureSuccessStatusCode();
        return (await Json(response)).GetProperty("nonce").GetString()!;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task AssertRejected(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // 不分原因同一句話，不告訴對方是 aud、iss 還是簽章不對
        Assert.Equal(FailedTitle, (await Json(response)).GetProperty("title").GetString());
    }

    private HttpClient ClientWithToken(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<AppUser[]> UsersWithOid(string oid)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AoiDbContext>();
        return await db.Users.AsNoTracking().Where(u => u.ExternalSubject == oid).ToArrayAsync();
    }

    private static MultipartFormDataContent EmptyCsv() =>
        new() { { new ByteArrayContent("machine_code,panel_serial,inspected_at,verdict,defect_type\n"u8.ToArray()), "file", "empty.csv" } };

    [Fact]
    public async Task 正確的ID_token_換到本系統的token_可以呼叫API()
    {
        var oid = NewOid();

        var response = await SignIn(_factory, n => FakeEntra.IdToken(n, oid));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal($"entra-{oid}", body.GetProperty("username").GetString());
        Assert.Equal("王小明", body.GetProperty("displayName").GetString());
        var me = await Json(await ClientWithToken(body.GetProperty("token").GetString()!).GetAsync("/api/auth/me"));
        Assert.Equal($"entra-{oid}", me.GetProperty("username").GetString());
    }

    [Fact]
    public async Task 第一次登入建帳號_預設檢視者_沒有密碼()
    {
        var oid = NewOid();

        var body = await Json(await SignIn(_factory, n => FakeEntra.IdToken(n, oid)));

        Assert.Equal("Viewer", body.GetProperty("role").GetString());
        var user = Assert.Single(await UsersWithOid(oid));
        Assert.Equal((ExternalIdentity.EntraProvider, FakeEntra.TenantId, (string?)null), (user.ExternalProvider, user.ExternalTenantId, user.PasswordHash));
    }

    [Fact]
    public async Task 再次登入沿用同一個帳號_顯示名稱跟著Entra更新()
    {
        var oid = NewOid();

        var first = await Json(await SignIn(_factory, n => FakeEntra.IdToken(n, oid, name: "王小明")));
        var second = await Json(await SignIn(_factory, n => FakeEntra.IdToken(n, oid, name: "王小明（品保課）")));

        Assert.Equal(first.GetProperty("username").GetString(), second.GetProperty("username").GetString());
        var user = Assert.Single(await UsersWithOid(oid));
        Assert.Equal("王小明（品保課）", user.DisplayName);
    }

    [Fact]
    public async Task App_Role_對應到品管人員_拿掉之後下次登入降回檢視者()
    {
        var oid = NewOid();

        var asQa = await Json(await SignIn(_factory, n => FakeEntra.IdToken(n, oid, roles: ["AOI.QA"])));
        var qaImport = await ClientWithToken(asQa.GetProperty("token").GetString()!).PostAsync("/api/batches", EmptyCsv());
        var asViewer = await Json(await SignIn(_factory, n => FakeEntra.IdToken(n, oid, roles: [])));
        var viewerImport = await ClientWithToken(asViewer.GetProperty("token").GetString()!).PostAsync("/api/batches", EmptyCsv());

        Assert.Equal("Qa", asQa.GetProperty("role").GetString());
        Assert.NotEqual(HttpStatusCode.Forbidden, qaImport.StatusCode);
        Assert.Equal("Viewer", asViewer.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, viewerImport.StatusCode);
    }

    [Fact]
    public async Task 第一次登入兩個請求同時送_只建一個帳號_兩邊都成功()
    {
        var oid = NewOid();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SignIn(_factory, n => FakeEntra.IdToken(n, oid))));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(await UsersWithOid(oid));
    }

    [Fact]
    public async Task aud不是這個應用程式_回401()
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), audience: "00000003-0000-0000-c000-000000000000")));
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/72f988bf-0000-4000-8000-000000000002/v2.0")]
    [InlineData("https://sts.windows.net/72f988bf-0000-4000-8000-000000000001/")]
    [InlineData("https://evil.example.com/72f988bf-0000-4000-8000-000000000001/v2.0")]
    public async Task iss不是信任的租用戶_回401(string issuer)
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), issuer: issuer)));
    }

    [Fact]
    public async Task 別的租用戶簽的token_iss與tid一致也不接受()
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.OtherTenantId)));
    }

    [Fact]
    public async Task 過期的token_回401()
    {
        var issuedAt = DateTime.UtcNow.AddHours(-2);

        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), issuedAt: issuedAt, expires: issuedAt.AddHours(1))));
    }

    [Fact]
    public async Task 還沒過期但簽發超過10分鐘_不能拿來換token()
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), issuedAt: DateTime.UtcNow.AddMinutes(-30))));
    }

    [Fact]
    public async Task 簽章不是Entra的金鑰_回401()
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), key: FakeEntra.ForgedKey)));
    }

    [Fact]
    public async Task 竄改內容_簽章對不上_回401()
    {
        var parts = FakeEntra.IdToken(await Nonce(_factory), NewOid()).Split('.');
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64UrlEncoder.Decode(parts[1]))!;
        payload["roles"] = JsonSerializer.SerializeToElement(new[] { "AOI.QA" });
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(payload))}.{parts[2]}";

        await AssertRejected(await SignIn(_factory, tampered));
    }

    [Fact]
    public async Task 沒有簽章的token_alg_none_回401()
    {
        var unsigned = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = FakeEntra.IssuerOf(FakeEntra.TenantId),
            Audience = FakeEntra.ClientId,
            Claims = new Dictionary<string, object> { ["tid"] = FakeEntra.TenantId, ["oid"] = NewOid(), ["nonce"] = await Nonce(_factory) },
        });

        await AssertRejected(await SignIn(_factory, unsigned));
    }

    [Theory]
    [InlineData("scp", "access_as_user")]
    [InlineData("idtyp", "app")]
    [InlineData("idtyp", "user")]
    [InlineData("azp", FakeEntra.ClientId)]
    [InlineData("appid", FakeEntra.ClientId)]
    public async Task access_token_不能當ID_token用_回401(string claim, string value)
    {
        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), extraClaims: new Dictionary<string, object> { [claim] = value })));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    public async Task 不是JWT_回401(string idToken)
    {
        await AssertRejected(await SignIn(_factory, idToken));
    }

    [Fact]
    public async Task 用Microsoft帳號建立的帳號_不能用帳號密碼登入()
    {
        var oid = NewOid();
        await SignIn(_factory, n => FakeEntra.IdToken(n, oid));

        // 帳號不存在時拿來比對的替身雜湊剛好是 viewer 的；沒擋的話 demo-viewer 會登入成功
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = $"entra-{oid}", password = "demo-viewer" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task 沒設定Entra_設定端點回停用_換token一律401()
    {
        var client = fixture.Factory.CreateClient();

        var config = await Json(await client.GetAsync("/api/auth/config"));
        var nonce = await client.PostAsync("/api/auth/entra/nonce", null);
        var response = await SignIn(fixture.Factory, FakeEntra.IdToken("任意的 nonce", NewOid()));

        Assert.False(config.GetProperty("entra").GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, config.GetProperty("entra").GetProperty("clientId").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, nonce.StatusCode);
        await AssertRejected(response);
    }

    [Fact]
    public async Task 有設定Entra_設定端點不用登入_回ClientId與authority()
    {
        var entra = (await Json(await _factory.CreateClient().GetAsync("/api/auth/config"))).GetProperty("entra");

        Assert.True(entra.GetProperty("enabled").GetBoolean());
        Assert.Equal(FakeEntra.ClientId, entra.GetProperty("clientId").GetString());
        Assert.Equal($"https://login.microsoftonline.com/{FakeEntra.TenantId}", entra.GetProperty("authority").GetString());
    }

    [Fact]
    public async Task 多租用戶_tid代進issuer範本_只接受允許清單裡的租用戶()
    {
        await using var multi = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = "organizations";
            o.AllowedTenantIds = FakeEntra.TenantId;
        }, metadataIssuer: FakeEntra.IssuerTemplate);

        var allowed = await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.TenantId));
        var notAllowed = await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.OtherTenantId));
        // tid 是允許的租用戶，iss 卻是別的租用戶：兩者必須一致
        var mismatched = await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.TenantId, issuer: FakeEntra.IssuerOf(FakeEntra.OtherTenantId)));

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        await AssertRejected(notAllowed);
        await AssertRejected(mismatched);
    }

    [Fact]
    public void 有設定ClientId但其他欄位不對_API啟動失敗()
    {
        using var broken = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = null;
            o.RoleMap = "AOI.QA=Admin";
        }, metadataIssuer: FakeEntra.IssuerOf(FakeEntra.TenantId));

        var error = Assert.ThrowsAny<Exception>(() => broken.Server);

        Assert.Contains("Entra:TenantId", error.ToString());
        Assert.Contains("Entra:RoleMap", error.ToString());
    }

    [Fact]
    public async Task 同一張ID_token換第二次_nonce已經用過_回401()
    {
        var idToken = FakeEntra.IdToken(await Nonce(_factory), NewOid());

        var first = await SignIn(_factory, idToken);
        var replay = await SignIn(_factory, idToken);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await AssertRejected(replay);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("自己編的.1999999999.偽造的簽章")]
    public async Task 沒有nonce或不是本系統發的nonce_回401(string? nonce)
    {
        await AssertRejected(await SignIn(_factory, FakeEntra.IdToken(nonce, NewOid())));
    }

    [Fact]
    public async Task 合法nonce被竄改到期時間_HMAC對不上_回401()
    {
        var parts = (await Nonce(_factory)).Split('.');
        var extended = $"{parts[0]}.{long.Parse(parts[1]) + 3600}.{parts[2]}";

        await AssertRejected(await SignIn(_factory, FakeEntra.IdToken(extended, NewOid())));
    }

    [Fact]
    public async Task nonce超過10分鐘_回401()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var factory = _factory.WithWebHostBuilder(host => host.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        var nonce = await Nonce(factory);

        clock.Advance(LoginNonces.Lifetime + TimeSpan.FromSeconds(1));

        await AssertRejected(await SignIn(factory, FakeEntra.IdToken(nonce, NewOid())));
    }

    [Fact]
    public async Task alg_confusion_拿公鑰PEM當HS256密鑰簽的token_回401()
    {
        // 經典攻擊：驗證端若照 token 的 alg 決定演算法，會拿 RSA 公鑰（公開的）當 HMAC 密鑰驗證，攻擊者就能自己簽
        var publicPem = Encoding.UTF8.GetBytes(FakeEntra.SigningKey.Rsa.ExportSubjectPublicKeyInfoPem());
        var forged = new SymmetricSecurityKey(publicPem) { KeyId = FakeEntra.SigningKey.KeyId };

        await AssertRejected(await SignIn(_factory, n => FakeEntra.IdToken(n, NewOid(), roles: ["AOI.QA"],
            signingCredentials: new SigningCredentials(forged, SecurityAlgorithms.HmacSha256))));
    }

    [Fact]
    public void 個人帳號的租用戶列進允許清單_API啟動失敗()
    {
        using var broken = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = "organizations";
            o.AllowedTenantIds = EntraOptions.ConsumerTenantId;
        }, metadataIssuer: FakeEntra.IssuerTemplate);

        var error = Assert.ThrowsAny<Exception>(() => broken.Server);

        Assert.Contains(EntraOptions.ConsumerTenantId, error.ToString());
    }

    [Fact]
    public async Task 多租用戶_個人帳號租用戶簽的token_回401()
    {
        await using var multi = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = "organizations";
            o.AllowedTenantIds = FakeEntra.TenantId;
        }, metadataIssuer: FakeEntra.IssuerTemplate);

        await AssertRejected(await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: EntraOptions.ConsumerTenantId)));
    }

    [Fact]
    public async Task 沒有App_Role但oid在對照表_是品管人員_同一個email不算數()
    {
        var oid = NewOid();
        await using var factory = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = FakeEntra.TenantId;
            o.ObjectIdRoles = $"{oid}=Qa";
        }, metadataIssuer: FakeEntra.IssuerOf(FakeEntra.TenantId));

        var listed = await Json(await SignIn(factory, n => FakeEntra.IdToken(n, oid)));
        // 同一個 email（preferred_username）、不同的 oid：不會因為 email 一樣就拿到品管權限
        var sameEmail = await Json(await SignIn(factory, n => FakeEntra.IdToken(n, NewOid())));

        Assert.Equal("Qa", listed.GetProperty("role").GetString());
        Assert.Equal("Viewer", sameEmail.GetProperty("role").GetString());
    }

    private (WebApplicationFactory<Program> Factory, FakeOidcEndpoint Oidc, FakeTimeProvider Clock) RealMetadataFactory(string keyIssuer = FakeEntra.IssuerTemplate)
    {
        // 不換掉 ConfigurationManager，只換掉它的 HTTP：用真的 ConfigurationManager 量它多久去抓一次
        var oidc = new FakeOidcEndpoint(FakeEntra.IssuerOf(FakeEntra.TenantId), keyIssuer);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var factory = fixture.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.Configure<EntraOptions>(o =>
            {
                o.ClientId = FakeEntra.ClientId;
                o.TenantId = FakeEntra.TenantId;
            });
            services.AddHttpClient(EntraMetadata.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => oidc);
            services.AddSingleton<TimeProvider>(clock);
            ApiFixture.RemoveBackgroundWorkers(services);
        }));
        return (factory, oidc, clock);
    }

    [Fact]
    public async Task 真的ConfigurationManager_從metadata與JWKS抓公鑰_登入成功()
    {
        var (factory, oidc, _) = RealMetadataFactory();
        await using var owned = factory;

        var response = await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((1, 1), (oidc.MetadataRequests, oidc.JwksRequests));
    }

    [Fact]
    public async Task 亂填kid_不會讓每個請求都去重抓JWKS()
    {
        var (factory, oidc, _) = RealMetadataFactory();
        await using var owned = factory;
        var unknownKid = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "attacker-chosen-kid" };

        for (var i = 0; i < 20; i++)
            await AssertRejected(await SignIn(factory, n => FakeEntra.IdToken(n, NewOid(), key: unknownKid)));
        var stillWorks = await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()));

        // 第一次抓一份；不認得的 kid 會要求重抓，但 RefreshInterval（5 分鐘）內最多再抓一次
        Assert.InRange(oidc.JwksRequests, 1, 2);
        Assert.Equal(HttpStatusCode.OK, stillWorks.StatusCode);
    }

    [Fact]
    public async Task Microsoft連不上_冷卻期間直接401不再去抓_冷卻過後恢復()
    {
        var (factory, oidc, clock) = RealMetadataFactory();
        await using var owned = factory;
        oidc.IsDown = true;

        for (var i = 0; i < 10; i++)
            await AssertRejected(await SignIn(factory, n => FakeEntra.IdToken(n, NewOid())));
        var attemptsWhileDown = oidc.MetadataRequests;

        oidc.IsDown = false;
        var duringCooldown = await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()));
        var attemptsDuringCooldown = oidc.MetadataRequests;
        clock.Advance(EntraMetadata.FailureCooldown + TimeSpan.FromSeconds(1));
        var afterCooldown = await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()));

        // 10 個請求只抓一次，冷卻期間連線也不碰 Microsoft
        Assert.Equal(1, attemptsWhileDown);
        Assert.Equal(1, attemptsDuringCooldown);
        await AssertRejected(duringCooldown);
        Assert.Equal(HttpStatusCode.OK, afterCooldown.StatusCode);
    }

    [Fact]
    public async Task ConfigurationManager本身_還沒成功抓過時每次呼叫都會重抓()
    {
        // 記錄 IdentityModel 的實際行為（不是假設）：這就是 EntraMetadata 要自己加冷卻的原因
        var oidc = new FakeOidcEndpoint(FakeEntra.IssuerOf(FakeEntra.TenantId)) { IsDown = true };
        var manager = new ConfigurationManager<OpenIdConnectConfiguration>(
            $"https://login.microsoftonline.com/{FakeEntra.TenantId}/v2.0/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(new HttpClient(oidc)) { RequireHttps = true });

        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => manager.GetConfigurationAsync(CancellationToken.None));

        Assert.True(oidc.MetadataRequests >= 3, $"抓了 {oidc.MetadataRequests} 次");
    }

    [Fact]
    public async Task 驗證失敗不作廢nonce_同一個nonce接著送正確的token可以登入()
    {
        var nonce = await Nonce(_factory);
        var oid = NewOid();

        var wrongAudience = await SignIn(_factory, FakeEntra.IdToken(nonce, oid, audience: "00000003-0000-0000-c000-000000000000"));
        var correct = await SignIn(_factory, FakeEntra.IdToken(nonce, oid));

        await AssertRejected(wrongAudience);
        Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
    }

    [Fact]
    public async Task ClientId寫成大寫加空白_aud照樣比對得上_設定端點回小寫()
    {
        await using var factory = EntraFactory(o =>
        {
            o.ClientId = $"  {FakeEntra.ClientId.ToUpperInvariant()} ";
            o.TenantId = FakeEntra.TenantId;
        }, metadataIssuer: FakeEntra.IssuerOf(FakeEntra.TenantId));

        var config = (await Json(await factory.CreateClient().GetAsync("/api/auth/config"))).GetProperty("entra");
        var response = await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()));

        Assert.Equal(FakeEntra.ClientId, config.GetProperty("clientId").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task 簽章金鑰的issuer是別的租用戶_就算簽章對也不收()
    {
        // JWKS 裡這把金鑰標明屬於另一個租用戶：token 的 iss 是我們的租用戶，金鑰卻不是它的（Storm-0558 型的問題）
        var (factory, _, _) = RealMetadataFactory(keyIssuer: FakeEntra.IssuerOf(FakeEntra.OtherTenantId));
        await using var owned = factory;

        await AssertRejected(await SignIn(factory, n => FakeEntra.IdToken(n, NewOid())));
    }

    [Fact]
    public async Task 簽章金鑰的issuer是這個租用戶_可以登入()
    {
        var (factory, _, _) = RealMetadataFactory(keyIssuer: FakeEntra.IssuerOf(FakeEntra.TenantId));
        await using var owned = factory;

        Assert.Equal(HttpStatusCode.OK, (await SignIn(factory, n => FakeEntra.IdToken(n, NewOid()))).StatusCode);
    }

    [Fact]
    public async Task 多租用戶_只有主租用戶的AOI_QA採信_其他租用戶帶AOI_QA或列在oid對照表仍是檢視者()
    {
        var otherTenantOid = NewOid();
        await using var multi = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = "organizations";
            o.AllowedTenantIds = $"{FakeEntra.TenantId},{FakeEntra.OtherTenantId}";
            o.HomeTenantId = FakeEntra.TenantId;
            o.ObjectIdRoles = $"{otherTenantOid}=Qa";
        }, metadataIssuer: FakeEntra.IssuerTemplate);

        var homeQa = await Json(await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.TenantId, roles: ["AOI.QA"])));
        var otherWithRole = await Json(await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.OtherTenantId, roles: ["AOI.QA"])));
        var otherInOidMap = await Json(await SignIn(multi, n => FakeEntra.IdToken(n, otherTenantOid, tenantId: FakeEntra.OtherTenantId)));

        Assert.Equal("Qa", homeQa.GetProperty("role").GetString());
        Assert.Equal("Viewer", otherWithRole.GetProperty("role").GetString());
        Assert.Equal("Viewer", otherInOidMap.GetProperty("role").GetString());
    }

    [Fact]
    public async Task 多租用戶沒設主租用戶_帶AOI_QA也是檢視者()
    {
        await using var multi = EntraFactory(o =>
        {
            o.ClientId = FakeEntra.ClientId;
            o.TenantId = "organizations";
            o.AllowedTenantIds = FakeEntra.TenantId;
        }, metadataIssuer: FakeEntra.IssuerTemplate);

        var body = await Json(await SignIn(multi, n => FakeEntra.IdToken(n, NewOid(), tenantId: FakeEntra.TenantId, roles: ["AOI.QA"])));

        Assert.Equal("Viewer", body.GetProperty("role").GetString());
    }
}

/// <summary>假的 Entra OIDC 端點：回 metadata 與 JWKS，記下被抓了幾次；IsDown 時模擬連不上。</summary>
public sealed class FakeOidcEndpoint(string issuer, string keyIssuer = FakeEntra.IssuerTemplate) : HttpMessageHandler
{
    private const string JwksUri = "https://login.microsoftonline.com/fake/discovery/v2.0/keys";

    private int _metadataRequests;
    private int _jwksRequests;

    public bool IsDown { get; set; }
    public int MetadataRequests => Volatile.Read(ref _metadataRequests);
    public int JwksRequests => Volatile.Read(ref _jwksRequests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isMetadata = request.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal);
        if (isMetadata) Interlocked.Increment(ref _metadataRequests);
        else Interlocked.Increment(ref _jwksRequests);
        if (IsDown) throw new HttpRequestException("模擬連不上 login.microsoftonline.com");

        var body = isMetadata
            ? JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["issuer"] = issuer,
                ["jwks_uri"] = JwksUri,
                ["authorization_endpoint"] = "https://login.microsoftonline.com/fake/oauth2/v2.0/authorize",
                ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
            })
            : FakeEntra.Jwks(keyIssuer);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    protected override void Dispose(bool disposing) { }
}
