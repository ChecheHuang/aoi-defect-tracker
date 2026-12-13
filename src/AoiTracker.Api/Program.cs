using System.Text.Json.Serialization;
using AoiTracker.Api.Imports;
using AoiTracker.Domain;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Aoi")
    ?? throw new InvalidOperationException("缺少連線字串 ConnectionStrings:Aoi（本機用 dotnet user-secrets 設定，見 README）");

builder.Services.AddDbContext<AoiDbContext>(options => options.UseOracle(connectionString));
builder.Services.AddScoped<CsvImporter>();
builder.Services.AddSingleton(TimeProvider.System);

builder.Services
    .AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o => o.SwaggerDoc("v1", new() { Title = "AOI 不良品追蹤 API", Version = "v1" }));

// Vite 開發伺服器的來源；正式環境由反向代理同源提供，不需要 CORS
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
     .AllowAnyHeader()
     .AllowAnyMethod()));

var app = builder.Build();

// 業務規則違反（DomainException）回 400，其餘未預期錯誤回 500，格式都是 RFC 7807 Problem Details
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, title) = error is DomainException
        ? (StatusCodes.Status400BadRequest, error.Message)
        : (StatusCodes.Status500InternalServerError, "伺服器發生未預期的錯誤");
    context.Response.StatusCode = status;
    await Results.Problem(title: title, statusCode: status).ExecuteAsync(context);
}));

app.UseSwagger();
app.UseSwaggerUI();
app.UseCors();
app.MapControllers();

if (app.Configuration.GetValue("Database:MigrateOnStartup", defaultValue: false))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AoiDbContext>().Database.MigrateAsync();
}

app.Run();
