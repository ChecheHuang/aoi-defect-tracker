using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.MsSql;

namespace AoiTracker.Api.Tests;

/// <summary>啟動一個真的 SQL Server 容器，API 啟動時自動套 migration。所有測試共用同一個。</summary>
public sealed class ApiFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private WebApplicationFactory<Program>? _factory;

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("尚未初始化");

    public async Task InitializeAsync()
    {
        await _sql.StartAsync();
        // Program.cs 在建立 host 時就讀設定，用環境變數最可靠
        Environment.SetEnvironmentVariable("Database__Provider", "SqlServer");
        Environment.SetEnvironmentVariable("Database__MigrateOnStartup", "true");
        Environment.SetEnvironmentVariable("ConnectionStrings__Aoi", _sql.GetConnectionString());
        _factory = new WebApplicationFactory<Program>();
        _ = _factory.Server; // 觸發啟動與 migration
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        await _sql.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}
