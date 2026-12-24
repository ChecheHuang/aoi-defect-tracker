using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AoiTracker.Api.Background;
using AoiTracker.Api.Images;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.MsSql;
using Testcontainers.Oracle;

namespace AoiTracker.Api.Tests;

/// <summary>
/// 啟動一個真的資料庫容器，API 啟動時自動套 migration。所有測試共用同一個。
/// 環境變數 AOI_TEST_DATABASE 決定用 SqlServer（預設）或 Oracle，同一套測試兩邊都要過。
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string DatabaseVariable = "AOI_TEST_DATABASE";

    private static readonly string Provider = Environment.GetEnvironmentVariable(DatabaseVariable) ?? "SqlServer";

    private readonly DockerContainer _database = Provider switch
    {
        "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
        // 跟 compose.yaml 用同一個映像，測到的行為才跟實際部署一致
        "Oracle" => new OracleBuilder("gvenzl/oracle-free:23-slim-faststart").Build(),
        _ => throw new InvalidOperationException($"{DatabaseVariable} 只能是 SqlServer 或 Oracle，目前是「{Provider}」"),
    };

    public const string GeminiTestKey = "test-gemini-key";

    private WebApplicationFactory<Program>? _factory;

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("尚未初始化");

    /// <summary>假的 Gemini：測試不打真的 API，每個測試自己決定它要回什麼。</summary>
    public FakeGeminiHandler Gemini { get; } = new();

    /// <summary>影像檔放在這次測試專用的暫存資料夾，結束時刪掉。</summary>
    public string ImageRoot { get; } = Path.Combine(Path.GetTempPath(), $"aoi-test-images-{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        await _database.StartAsync();
        // Program.cs 在建立 host 時就讀設定，用環境變數最可靠
        Environment.SetEnvironmentVariable("Database__Provider", Provider);
        Environment.SetEnvironmentVariable("Database__MigrateOnStartup", "true");
        Environment.SetEnvironmentVariable("ConnectionStrings__Aoi", ((IDatabaseContainer)_database).GetConnectionString());
        Environment.SetEnvironmentVariable("Auth__SigningKey", "只給測試用的簽章金鑰-0123456789-abcdefghijklmnop");
        Environment.SetEnvironmentVariable("Images__RootPath", ImageRoot);
        Environment.SetEnvironmentVariable("Gemini__ApiKey", GeminiTestKey);
        // 測試從同一個來源送很多次登入；限流本身在 RateLimitTests 另外用小的上限測
        Environment.SetEnvironmentVariable("Auth__RateLimit__PermitPerMinute", "1000000");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            services.AddHttpClient<GeminiImageAssessor>().ConfigurePrimaryHttpMessageHandler(() => Gemini)));
        _ = _factory.Server; // 觸發啟動與 migration
    }

    /// <summary>
    /// 另外建 factory（換時鐘、換設定）時呼叫：拿掉那個 host 自己的背景 worker，
    /// 全部測試共用同一個資料庫，只讓主 factory 的 worker 處理佇列，才不會兩個 worker 搶同一張、或用錯的設定處理別的測試的影像。
    /// </summary>
    public static void RemoveBackgroundWorkers(IServiceCollection services, params Type[] workerTypes)
    {
        var types = workerTypes.Length == 0 ? [typeof(AiAssessmentWorker)] : workerTypes;
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) && types.Contains(d.ImplementationType)).ToList())
            services.Remove(descriptor);
    }

    /// <summary>叫醒主 factory 的 AI 初判 worker（別的 factory 排進佇列的影像，它要等下一輪輪詢才會看到）。</summary>
    public void WakeAiWorker() => Factory.Services.GetRequiredService<AiQueueSignal>().Notify();

    /// <summary>用示範帳號登入，回傳帶著 token 的 client。示範帳號的密碼是 demo-帳號。</summary>
    public async Task<HttpClient> ClientAsAsync(string username, WebApplicationFactory<Program>? factory = null)
    {
        var client = (factory ?? Factory).CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password = $"demo-{username}" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(ImageRoot)) Directory.Delete(ImageRoot, recursive: true);
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
