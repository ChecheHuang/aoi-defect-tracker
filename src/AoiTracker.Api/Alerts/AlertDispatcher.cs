using AoiTracker.Api.Background;
using AoiTracker.Domain.Alerts;
using AoiTracker.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AoiTracker.Api.Alerts;

/// <summary>
/// 送一則到期的告警（outbox 模式：要送的東西先寫進資料庫，再由這裡送）。送失敗記下原因、排下一次，次數用完就放棄；接收端回 4xx（408、429 除外）直接放棄。
/// 送到一半程序掛掉的話，租約到了會再送一次：至少送一次（at-least-once），接收端偶爾可能收到重複的。
/// </summary>
public sealed class AlertDispatcher(AoiDbContext db, WebhookSender sender, TimeProvider clock, ILogger<AlertDispatcher> logger)
{
    /// <summary>沒有到期的告警回 false。</summary>
    public async Task<bool> DeliverNextAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var alert = await db.YieldAlerts
            .Where(a => a.DeliveryStatus == AlertDeliveryStatus.Pending && a.NextAttemptAtUtc <= now)
            .OrderBy(a => a.NextAttemptAtUtc)
            .ThenBy(a => a.Id)
            .FirstOrDefaultAsync(ct);
        if (alert is null) return false;

        var shouldSend = alert.BeginAttempt(now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // 別的 worker 先取走了
            db.ChangeTracker.Clear();
            return true;
        }
        if (!shouldSend)
        {
            logger.LogWarning("告警 {AlertId} 已經試了 {Attempts} 次，放棄", alert.Id, alert.Attempts);
            db.ChangeTracker.Clear();
            return true;
        }

        try
        {
            await sender.SendAsync(alert.Message, ct);
            alert.RecordDelivered(clock.GetUtcNow().UtcDateTime);
        }
        catch (HttpRequestException e) when (e.StatusCode is { } status && WebhookSender.IsPermanentRejection(status))
        {
            logger.LogWarning(e, "告警 {AlertId} 被 webhook 拒收（HTTP {Status}），不再重試", alert.Id, (int?)e.StatusCode);
            alert.RecordRejected(Describe(e));
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(e, "告警 {AlertId} 第 {Attempt} 次送出失敗", alert.Id, alert.Attempts);
            alert.RecordFailure(error: Describe(e), nowUtc: clock.GetUtcNow().UtcDateTime);
        }

        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("告警 {AlertId} 這次送太久，已被另一次接手，這次的結果不寫入", alert.Id);
        }
        db.ChangeTracker.Clear();
        return true;
    }

    // 只記概括的原因：webhook 網址本身含有密鑰，例外訊息可能帶著網址
    private static string Describe(Exception e) => e switch
    {
        TaskCanceledException => $"webhook 逾時（{WebhookSender.Timeout.TotalSeconds:0} 秒）",
        HttpRequestException { StatusCode: { } status } => $"webhook 回應 HTTP {(int)status}",
        _ => "連不上 webhook",
    };
}

/// <summary>告警的送出 worker。沒設定 webhook 網址就不啟動。</summary>
public sealed class AlertWorker(IServiceScopeFactory scopes, AlertSignal signal, IOptions<AlertOptions> options, ILogger<AlertWorker> logger)
    : BackgroundService
{
    // 新告警會直接叫醒；輪詢是給「重試的時間到了」與程序重啟前留下的
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.IsEnabled)
        {
            logger.LogInformation("沒有設定 Alerts:WebhookUrl，不啟用良率告警");
            return Task.CompletedTask;
        }

        return WorkerLoop.RunAsync(
            processOneAsync: async ct =>
            {
                await using var scope = scopes.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<AlertDispatcher>().DeliverNextAsync(ct);
            },
            waitAsync: ct => signal.WaitAsync(PollInterval, ct),
            logger: logger,
            name: "告警送出",
            stoppingToken: stoppingToken);
    }
}
