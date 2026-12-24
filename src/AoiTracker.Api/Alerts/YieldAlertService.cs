using AoiTracker.Api.Background;
using AoiTracker.Api.Reports;
using AoiTracker.Domain;
using AoiTracker.Domain.Alerts;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Alerts;

/// <summary>有告警要送。</summary>
public sealed class AlertSignal : WakeSignal;

/// <summary>
/// 匯入或複判之後評估告警：撈這幾天的 bucket → Domain 規則判斷 → 沒通知過的事件寫進 YIELD_ALERTS（等 worker 送）。
/// 這裡不送 webhook：送出慢或失敗都不該拖住匯入。
/// </summary>
public sealed class YieldAlertService(
    AoiDbContext db, IOptions<AlertOptions> options, AlertSignal signal, TimeProvider clock, ILogger<YieldAlertService> logger)
{
    /// <summary>
    /// 評估這些機台日。告警是附帶功能：評估失敗（例如資料庫剛好斷線）只記錯誤，不讓已經寫進去的匯入或複判變成失敗；
    /// 下一次同一天有匯入或複判時會再評估一次。
    /// </summary>
    public Task EvaluateAfterChangeAsync(IReadOnlyCollection<MachineDay> targets, CancellationToken ct) =>
        targets.Count == 0 ? Task.CompletedTask : EvaluateSafelyAsync(loadTargets: _ => Task.FromResult(targets), ct: ct);

    /// <summary>複判之後評估那片面板的機台日。查機台代碼也算在評估裡：沒啟用就不查，查失敗也不影響複判。</summary>
    public Task EvaluateAfterReviewAsync(InspectionResult result, CancellationToken ct) =>
        EvaluateSafelyAsync(
            loadTargets: async token =>
            {
                var machineCode = await db.Machines.Where(m => m.Id == result.MachineId).Select(m => m.Code).SingleAsync(token);
                return [YieldAlertRules.DayOf(machineCode: machineCode, inspectedAtUtc: result.InspectedAtUtc)];
            },
            ct: ct);

    private async Task EvaluateSafelyAsync(Func<CancellationToken, Task<IReadOnlyCollection<MachineDay>>> loadTargets, CancellationToken ct)
    {
        if (!options.Value.IsEnabled) return;
        try
        {
            await EvaluateAsync(targets: await loadTargets(ct), ct: ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "良率告警評估失敗，匯入與複判不受影響");
        }
    }

    private async Task EvaluateAsync(IReadOnlyCollection<MachineDay> targets, CancellationToken ct)
    {
        var thresholds = options.Value.ToThresholds();
        var from = targets.Min(t => t.TaiwanDate).AddDays(-thresholds.BaselineDays);
        var to = targets.Max(t => t.TaiwanDate);
        var buckets = await ReportData.LoadBucketsAsync(db: db, from: from, to: to, machine: null, ct: ct);
        var findings = YieldAlertRules.Evaluate(buckets: buckets, targets: targets, thresholds: thresholds);
        if (findings.Count == 0) return;

        var existing = await ExistingKeysAsync(findings: findings, ct: ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var fresh = findings.Where(f => !existing.Contains((f.Rule, f.MachineCode, f.TaiwanDate))).ToList();
        if (fresh.Count == 0) return;

        db.YieldAlerts.AddRange(fresh.Select(f => YieldAlert.FromFinding(finding: f, createdAtUtc: now)));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 兩個匯入同時判斷出同一個事件，後寫的被唯一索引擋下：對方已經記了，這邊不用再記
            db.ChangeTracker.Clear();
            var taken = await ExistingKeysAsync(findings: fresh, ct: ct);
            if (!fresh.All(f => taken.Contains((f.Rule, f.MachineCode, f.TaiwanDate)))) throw;
            return;
        }
        logger.LogInformation("新增 {Count} 筆良率告警", fresh.Count);
        signal.Notify();
    }

    private async Task<HashSet<(AlertRule, string, DateOnly)>> ExistingKeysAsync(IReadOnlyCollection<AlertFinding> findings, CancellationToken ct)
    {
        var dates = findings.Select(f => f.TaiwanDate).Distinct().ToList();
        var rows = await db.YieldAlerts
            .Where(a => dates.Contains(a.TaiwanDate))
            .Select(a => new { a.Rule, a.MachineCode, a.TaiwanDate })
            .ToListAsync(ct);
        return rows.Select(r => (r.Rule, r.MachineCode, r.TaiwanDate)).ToHashSet();
    }
}
