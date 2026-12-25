namespace AoiTracker.Domain.Alerts;

public enum AlertDeliveryStatus
{
    /// <summary>還沒送成功，等下一次嘗試。</summary>
    Pending,
    Delivered,
    /// <summary>試了 <see cref="YieldAlert.MaxAttempts"/> 次都失敗，或接收端明確拒收，放棄。</summary>
    Failed,
}

/// <summary>
/// 一個已經判定要通知的告警事件與它的送出狀態。（規則、機台、日期）唯一：同一個事件只記一次、只通知一次。
/// 送出失敗不會影響匯入：匯入只負責寫這一列，背景 worker 負責送與重試。
/// </summary>
public class YieldAlert
{
    public const int MaxMessageLength = 500;
    public const int MaxErrorLength = 500;
    public const int MaxAttempts = 5;

    /// <summary>取走一次送出時先把下次時間往後推這麼久：送到一半程序掛掉，過了這段時間別人（或重啟後）才會再送。比 webhook 逾時長。</summary>
    public static readonly TimeSpan SendLease = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(10);

    public long Id { get; init; }
    public AlertRule Rule { get; init; }
    public required string MachineCode { get; init; }
    public DateOnly TaiwanDate { get; init; }
    public double Observed { get; init; }
    public double Threshold { get; init; }
    public int SampleSize { get; init; }
    public required string Message { get; init; }
    public DateTime CreatedAtUtc { get; init; }

    public AlertDeliveryStatus DeliveryStatus { get; private set; }
    /// <summary>試過幾次。也是併發權杖：取走與寫回都帶著它當條件，兩個 worker 不會把同一則送兩次。</summary>
    public int Attempts { get; private set; }
    public DateTime NextAttemptAtUtc { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? DeliveredAtUtc { get; private set; }

    public static YieldAlert FromFinding(AlertFinding finding, DateTime createdAtUtc)
    {
        if (createdAtUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("建立時間必須是 UTC", nameof(createdAtUtc));
        return new YieldAlert
        {
            Rule = finding.Rule,
            MachineCode = finding.MachineCode,
            TaiwanDate = finding.TaiwanDate,
            Observed = finding.Observed,
            Threshold = finding.Threshold,
            SampleSize = finding.SampleSize,
            Message = finding.Message.Length > MaxMessageLength ? finding.Message[..MaxMessageLength] : finding.Message,
            CreatedAtUtc = createdAtUtc,
            DeliveryStatus = AlertDeliveryStatus.Pending,
            NextAttemptAtUtc = createdAtUtc,
        };
    }

    public static bool IsDue(AlertDeliveryStatus status, DateTime nextAttemptAtUtc, DateTime nowUtc) =>
        status == AlertDeliveryStatus.Pending && nextAttemptAtUtc <= nowUtc;

    /// <summary>
    /// 開始送一次：次數加一，下次時間先推到租約結束（送成功或失敗會再改）。
    /// 次數已經用完（例如前幾次都在送到一半時程序掛掉、沒來得及記失敗）就直接放棄並回 false：呼叫端不要再送。
    /// </summary>
    public bool BeginAttempt(DateTime nowUtc)
    {
        if (!IsDue(status: DeliveryStatus, nextAttemptAtUtc: NextAttemptAtUtc, nowUtc: nowUtc))
            throw new InvalidOperationException($"告警 {Id} 現在不該送（{DeliveryStatus}，下次 {NextAttemptAtUtc:O}）");
        if (Attempts >= MaxAttempts)
        {
            DeliveryStatus = AlertDeliveryStatus.Failed;
            LastError ??= $"送了 {MaxAttempts} 次都沒有結果";
            return false;
        }
        Attempts++;
        NextAttemptAtUtc = nowUtc + SendLease;
        return true;
    }

    public void RecordDelivered(DateTime nowUtc)
    {
        DeliveryStatus = AlertDeliveryStatus.Delivered;
        DeliveredAtUtc = nowUtc;
        LastError = null;
    }

    /// <summary>這次送失敗：還有次數就排下一次（間隔每次加倍），用完就放棄。</summary>
    public void RecordFailure(string error, DateTime nowUtc)
    {
        LastError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        if (Attempts >= MaxAttempts)
        {
            DeliveryStatus = AlertDeliveryStatus.Failed;
            return;
        }
        NextAttemptAtUtc = nowUtc + RetryDelay(Attempts);
    }

    /// <summary>接收端明確拒收（例如網址錯、格式不收）：重送也是同樣結果，直接放棄，不佔用剩下的次數。</summary>
    public void RecordRejected(string error)
    {
        LastError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
        DeliveryStatus = AlertDeliveryStatus.Failed;
    }

    /// <summary>第 n 次失敗後等多久：30 秒、1 分、2 分、4 分…，最多 10 分鐘。</summary>
    public static TimeSpan RetryDelay(int attempts)
    {
        var delay = FirstRetryDelay * Math.Pow(2, Math.Max(0, attempts - 1));
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }
}
