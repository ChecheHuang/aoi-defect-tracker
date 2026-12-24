using AoiTracker.Api.Alerts;
using AoiTracker.Domain.Alerts;
using AoiTracker.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Controllers;

[ApiController]
[Route("api/alerts")]
public class AlertsController(AoiDbContext db, IOptions<AlertOptions> options) : ControllerBase
{
    private const int MaxLimit = 100;

    public sealed record AlertDto(
        long Id, AlertRule Rule, string MachineCode, DateOnly TaiwanDate, double Observed, double Threshold, int SampleSize,
        string Message, DateTime CreatedAtUtc, AlertDeliveryStatus DeliveryStatus, int Attempts, string? LastError, DateTime? DeliveredAtUtc);

    /// <param name="Enabled">有沒有設定 webhook；沒設定時不評估也不記錄告警。</param>
    public sealed record AlertList(bool Enabled, IReadOnlyList<AlertDto> Items);

    /// <summary>最近的良率告警與送出狀態，新的在前。</summary>
    [HttpGet]
    public async Task<AlertList> Recent([FromQuery] int limit = 20, CancellationToken ct = default)
    {
        var items = await db.YieldAlerts
            .OrderByDescending(a => a.CreatedAtUtc)
            .ThenByDescending(a => a.Id)
            .Take(Math.Clamp(limit, 1, MaxLimit))
            .Select(a => new AlertDto(
                a.Id, a.Rule, a.MachineCode, a.TaiwanDate, a.Observed, a.Threshold, a.SampleSize,
                a.Message, a.CreatedAtUtc, a.DeliveryStatus, a.Attempts, a.LastError, a.DeliveredAtUtc))
            .ToListAsync(ct);
        return new AlertList(Enabled: options.Value.IsEnabled, Items: items);
    }
}
