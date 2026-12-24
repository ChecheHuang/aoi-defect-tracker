using AoiTracker.Api.Images;

namespace AoiTracker.Api.Background;

/// <summary>
/// AI 初判的背景 worker：一次初判一張，把佇列做完就睡，有新工作（<see cref="AiQueueSignal"/>）或定期輪詢時醒來。
/// 一次只送一張是刻意的：模型服務有每分鐘的額度，平行送只會更快撞到 429。
/// </summary>
public sealed class AiAssessmentWorker(IServiceScopeFactory scopes, AiQueueSignal signal, ILogger<AiAssessmentWorker> logger) : BackgroundService
{
    // 訊號是程序內的；別的實例排進來的工作、程序重啟前留下的、卡住待接手的，靠輪詢撿起來。
    // 同一個程序裡的上傳會直接叫醒 worker，輪詢只是補漏，不用太密
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        WorkerLoop.RunAsync(
            processOneAsync: ProcessOneAsync,
            waitAsync: ct => signal.WaitAsync(PollInterval, ct),
            logger: logger,
            name: "AI 初判",
            stoppingToken: stoppingToken);

    // 每張用新的 scope（新的 DbContext），追蹤的實體不會越積越多
    private async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AiAssessmentQueue>().ProcessNextAsync(ct);
    }
}
