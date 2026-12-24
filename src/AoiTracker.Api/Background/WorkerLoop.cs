namespace AoiTracker.Api.Background;

/// <summary>背景 worker 共用的迴圈：有工作就一直做，做完就等；出錯記 log、等一下再試，不讓 worker 停掉。</summary>
public static class WorkerLoop
{
    // 資料庫連不上之類的錯誤，等一下再試，不要每秒狂打
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(10);

    /// <param name="processOneAsync">做一件工作；沒有工作可做回 false。</param>
    /// <param name="waitAsync">沒工作時要等多久（等訊號或輪詢間隔）。</param>
    public static async Task RunAsync(
        Func<CancellationToken, Task<bool>> processOneAsync,
        Func<CancellationToken, Task> waitAsync,
        ILogger logger,
        string name,
        CancellationToken stoppingToken)
    {
        // 讓出啟動流程：BackgroundService 的 ExecuteAsync 在第一個 await 之前是同步跑的，會擋住 host 啟動
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await processOneAsync(stoppingToken)) continue;
                await waitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // 工作狀態都在資料庫裡，這一輪失敗不會弄丟；記下來、等一下重試
                logger.LogError(e, "{Worker} worker 發生錯誤，{Seconds} 秒後重試", name, ErrorBackoff.TotalSeconds);
                try
                {
                    await Task.Delay(ErrorBackoff, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
