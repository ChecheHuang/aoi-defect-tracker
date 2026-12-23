using System.Text.Json.Serialization;
using AoiTracker.Api.Imports;
using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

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

// DomainException 是使用者輸入違反規則，回 400；同一片被別人搶先複判、同一批資料被別人搶先匯入回 409；其他回 500
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, title) = error switch
    {
        DomainException => (StatusCodes.Status400BadRequest, error.Message),
        DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "這片面板剛被其他人複判過，請重新查詢"),
        ImportConflictException => (StatusCodes.Status409Conflict, error.Message),
        _ => (StatusCodes.Status500InternalServerError, "伺服器發生未預期的錯誤"),
    };
    context.Response.StatusCode = status;
    await Results.Problem(title: title, statusCode: status).ExecuteAsync(context);
}));

app.UseSwagger();
app.UseSwaggerUI();
app.UseCors();
app.MapControllers();
// live：程序有在回應就算活著（給容器重啟判斷用）；ready：連得上資料庫才算就緒（給流量切換判斷用）
app.MapHealthChecks("/healthz/live", new() { Predicate = _ => false });
app.MapHealthChecks("/healthz/ready", new() { Predicate = check => check.Tags.Contains("ready") });

if (app.Configuration.GetValue("Database:MigrateOnStartup", defaultValue: false))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AoiDbContext>().Database.MigrateAsync();
}

app.Run();

// 整合測試用 WebApplicationFactory<Program> 需要看得到這個類別
public partial class Program;
