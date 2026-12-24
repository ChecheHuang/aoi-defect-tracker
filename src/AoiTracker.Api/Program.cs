using System.Text.Json.Serialization;
using AoiTracker.Api.Alerts;
using AoiTracker.Api.Auth;
using AoiTracker.Api.Background;
using AoiTracker.Api.Images;
using AoiTracker.Api.Imports;
using AoiTracker.Api.Inbox;
using AoiTracker.Domain;
using AoiTracker.Domain.Images;
using AoiTracker.Infrastructure;
using AoiTracker.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Aoi")
    ?? throw new InvalidOperationException("缺少連線字串 ConnectionStrings:Aoi（本機用 dotnet user-secrets 設定，見 README）");

// Database:Provider 決定用哪個資料庫；migration 放在各 provider 自己的專案，用 MigrationsAssembly 指過去
var provider = builder.Configuration.GetValue("Database:Provider", defaultValue: "Oracle");
builder.Services.AddDbContext<AoiDbContext>(options => _ = provider switch
{
    "Oracle" => options.UseOracle(connectionString, o => o.MigrationsAssembly("AoiTracker.Migrations.Oracle")),
    "SqlServer" => options.UseSqlServer(connectionString, o => o.MigrationsAssembly("AoiTracker.Migrations.SqlServer")),
    _ => throw new InvalidOperationException($"不支援的 Database:Provider「{provider}」，請用 Oracle 或 SqlServer"),
});
builder.Services.AddScoped<CsvImporter>();
builder.Services.AddSingleton(TimeProvider.System);

// 瑕疵影像：檔案放在 Images:RootPath（容器裡是掛 Docker volume 的資料夾），資料庫只存中繼資料
var imageRoot = builder.Configuration["Images:RootPath"] ?? Path.Combine(builder.Environment.ContentRootPath, "data", "images");
builder.Services.AddSingleton<IImageStore>(new FileSystemImageStore(imageRoot));
// Gemini:ApiKey 沒設定也能啟動，只是上傳的影像不會有 AI 建議
builder.Services.AddOptions<GeminiOptions>()
    .Bind(builder.Configuration.GetSection(GeminiOptions.Section))
    .Validate(o => o.HasValidEndpoint, "Gemini:Endpoint 必須是 http 或 https 開頭的完整網址")
    .ValidateOnStart();
builder.Services.AddHttpClient<GeminiImageAssessor>(client => client.Timeout = GeminiImageAssessor.Timeout);
builder.Services.AddScoped<DefectImageService>();
// AI 初判在背景做：上傳只把影像排進佇列（資料庫裡的狀態），worker 一張一張送模型
builder.Services.AddSingleton<AiQueueSignal>();
builder.Services.AddScoped<AiAssessmentQueue>();
builder.Services.AddHostedService<AiAssessmentWorker>();

// 機台自動匯入：Inbox:Path 沒設定就不啟用
builder.Services.AddOptions<InboxOptions>()
    .Bind(builder.Configuration.GetSection(InboxOptions.Section))
    .Validate(o => o.PollInterval > TimeSpan.Zero && o.StableFor >= TimeSpan.Zero && o.ImageWaitFor >= TimeSpan.Zero && o.EmptyFileGrace >= TimeSpan.Zero, "Inbox 的時間設定必須是正數")
    .ValidateOnStart();
builder.Services.AddScoped<InboxProcessor>();
builder.Services.AddHostedService<InboxWorker>();

// 良率異常告警：匯入與複判後評估、寫進 YIELD_ALERTS，背景 worker 用 webhook 送出。Alerts:WebhookUrl 沒設定就停用
builder.Services.AddOptions<AlertOptions>()
    .Bind(builder.Configuration.GetSection(AlertOptions.Section))
    .Validate(o => o.HasValidWebhookUrl, "Alerts:WebhookUrl 必須是 http 或 https 開頭的完整網址")
    .Validate(o => o.ThresholdProblems().Count == 0, "Alerts 的門檻設定不合理：良率門檻與誤判率增幅要介於 0 與 1，片數要是正整數，基準天數 1～90")
    .ValidateOnStart();
builder.Services.AddSingleton<AlertSignal>();
builder.Services.AddScoped<YieldAlertService>();
builder.Services.AddScoped<AlertDispatcher>();
// webhook 網址本身就是密鑰（Slack 的密鑰在路徑裡）：HttpClient 預設會用 Information 記下完整網址，
// 只遮 query string，所以把這個 client 的請求 log 全部拿掉；appsettings 也把這個分類調到 Warning，兩道都擋
builder.Services.AddHttpClient<WebhookSender>(client => client.Timeout = WebhookSender.Timeout).RemoveAllLoggers();
builder.Services.AddHostedService<AlertWorker>();

var signingKey = TokenIssuer.CreateKey(builder.Configuration["Auth:SigningKey"]);
builder.Services.AddSingleton(signingKey);
builder.Services.AddSingleton<TokenIssuer>();
// Microsoft Entra ID 單一登入（選用）：前端拿 ID token 來換本系統的 token，之後的流程跟帳號密碼登入一樣。
// Entra:ClientId 沒設定就停用；有設定時其他欄位不對就啟動失敗
builder.Services.AddOptions<EntraOptions>()
    .Bind(builder.Configuration.GetSection(EntraOptions.Section))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<EntraOptions>, EntraOptionsValidator>();
// OIDC metadata 與簽章金鑰（JWKS）：ConfigurationManager 預設快取 12 小時；遇到不認得的 kid 會要求重抓，
// 但兩次至少隔 RefreshInterval（預設 5 分鐘）。第一次有人用 Microsoft 登入時才會連線；停用時完全不連
builder.Services.AddHttpClient(EntraMetadata.HttpClientName, client => client.Timeout = EntraMetadata.FetchTimeout)
    // ConfigurationManager 是單例、一直用同一個 HttpClient，連線定期重建才會跟上 DNS 變動
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) });
builder.Services.AddSingleton<BaseConfigurationManager>(sp =>
    new ConfigurationManager<OpenIdConnectConfiguration>(
        sp.GetRequiredService<IOptions<EntraOptions>>().Value.MetadataAddress,
        new OpenIdConnectConfigurationRetriever(),
        new HttpDocumentRetriever(sp.GetRequiredService<IHttpClientFactory>().CreateClient(EntraMetadata.HttpClientName)) { RequireHttps = true }));
builder.Services.AddSingleton<EntraMetadata>();
builder.Services.AddSingleton<LoginNonces>();
builder.Services.AddSingleton<EntraTokenValidator>();
// 不用登入的登入端點依來源 IP 限流（Auth:RateLimit:PermitPerMinute）
builder.Services.AddLoginRateLimit(builder.Configuration);
// 在 Nginx 後面時，來源 IP 要從 X-Forwarded-For 取，限流才是「每個使用者」而不是「整個 Nginx」一桶。
// 只相信 ReverseProxy:KnownNetworks 列的網段（Nginx 所在的 Docker 網路）送來的標頭，別人自己帶 X-Forwarded-For 不算數；
// ReverseProxy:ForwardLimit 是從右往左採用幾個：預設 1 只取 Nginx 附加的最後一個；前面還有 Caddy 時設 2（見 README〈單一登入〉的登入限流說明）。
// 從 DI 的 IConfiguration 讀（測試的 UseSetting 才蓋得掉），ValidateOnStart 讓設定錯誤在啟動時就失敗
builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((o, configuration) =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = LoginRateLimit.ForwardLimit(configuration["ReverseProxy:ForwardLimit"]);
        foreach (var network in LoginRateLimit.KnownProxyNetworks(configuration["ReverseProxy:KnownNetworks"]))
            o.KnownIPNetworks.Add(network);
    })
    .ValidateOnStart();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // 不做 claim 名稱轉換，token 裡寫什麼就讀什麼
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new()
        {
            IssuerSigningKey = signingKey,
            // 只有這一個 API 發與收 token，沒有其他發行者或對象要區分
            ValidateIssuer = false,
            ValidateAudience = false,
            NameClaimType = AuthClaims.Username,
            RoleClaimType = AuthClaims.Role,
            ClockSkew = TimeSpan.FromMinutes(1),
        };
    });
// 預設全部要登入，新增端點時忘了標也不會變成公開；要公開的（登入、健康檢查）個別標 AllowAnonymous
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

builder.Services
    .AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddDbContextCheck<AoiDbContext>("database", tags: ["ready"]);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "AOI 不良品追蹤 API", Version = "v1" }));

// 只給 Vite 開發伺服器用
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
     .AllowAnyHeader()
     .AllowAnyMethod()));

var app = builder.Build();

app.UseForwardedHeaders();

// DomainException 是使用者輸入違反規則，回 400；同一片被別人搶先複判、同一批資料被別人搶先匯入、
// 同一張影像還在排隊或正在初判回 409；影像有紀錄但檔案不見了回 404；其他回 500
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, title) = error switch
    {
        DomainException => (StatusCodes.Status400BadRequest, error.Message),
        // 兩種情況是同一件事：送出時看到的狀態過期了（StaleReview），或讀出來到寫回去之間被改掉（併發權杖）
        StaleReviewException or DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, new StaleReviewException().Message),
        ImportConflictException => (StatusCodes.Status409Conflict, error.Message),
        AssessmentInProgressException => (StatusCodes.Status409Conflict, error.Message),
        ImageFileMissingException => (StatusCodes.Status404NotFound, error.Message),
        _ => (StatusCodes.Status500InternalServerError, "伺服器發生未預期的錯誤"),
    };
    context.Response.StatusCode = status;
    await Results.Problem(title: title, statusCode: status).ExecuteAsync(context);
}));

app.UseSwagger();
app.UseSwaggerUI();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
// live：程序有在回應就算活著（給容器重啟判斷用）；ready：連得上資料庫才算就緒（給流量切換判斷用）
app.MapHealthChecks("/healthz/live", new() { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/healthz/ready", new() { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();

if (app.Configuration.GetValue("Database:MigrateOnStartup", defaultValue: false))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AoiDbContext>().Database.MigrateAsync();
}

if (string.IsNullOrWhiteSpace(app.Configuration[$"{GeminiOptions.Section}:ApiKey"]))
    app.Logger.LogWarning("沒有設定 Gemini:ApiKey，瑕疵影像不會有 AI 初判建議");

app.Run();

// 整合測試用 WebApplicationFactory<Program> 需要看得到這個類別
public partial class Program;
