namespace AoiTracker.Api.Background;

/// <summary>
/// 叫醒背景 worker 的提示：有新工作時馬上處理，不用等下一輪輪詢。
/// 只是提示、不是佇列：工作本身存在資料庫，訊號掉了（程序重啟、別的實例送的）頂多等到下一輪輪詢才處理。
/// </summary>
public abstract class WakeSignal
{
    private readonly SemaphoreSlim _signal = new(initialCount: 0, maxCount: 1);

    public void Notify()
    {
        // 已經有一個訊號在等就不再加：worker 醒來後會把佇列裡的工作一次做完
        try { _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>等到有人叫醒、或過了 <paramref name="timeout"/>（定期輪詢，防止訊號遺失）。</summary>
    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>有影像排進 AI 初判佇列。</summary>
public sealed class AiQueueSignal : WakeSignal;
