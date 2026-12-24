namespace AoiTracker.Domain;

// 台灣沒有夏令時間，固定 UTC+8
public static class TaiwanTime
{
    // 報表在 SQL 裡用 AddHours 算台灣日期，所以另外提供整數的小時數
    public const int UtcOffsetHours = 8;
    private static readonly TimeSpan Offset = TimeSpan.FromHours(UtcOffsetHours);

    // 合理的日期範圍。擋掉 0001-01-01（沒帶參數時的預設值、機台軟體出錯時的輸出）和 9999-12-31：
    // 這兩個值加減 8 小時會超出 DateTime 的範圍，不先擋就是 500
    public static readonly DateOnly MinDate = new(2000, 1, 1);
    public static readonly DateOnly MaxDate = new(2100, 12, 31);

    public static bool IsReasonable(DateOnly date) => date >= MinDate && date <= MaxDate;

    public static DateTime ToUtc(DateTime taiwanLocal) =>
        DateTime.SpecifyKind(taiwanLocal - Offset, DateTimeKind.Utc);

    /// <summary>UTC 時間落在台灣的哪一天。</summary>
    public static DateOnly DateOf(DateTime utc) => DateOnly.FromDateTime(utc + Offset);

    public static DateTime StartOfDayUtc(DateOnly taiwanDate) => ToUtc(taiwanDate.ToDateTime(TimeOnly.MinValue));

    // 回傳 [Start, End)，End 是 to 隔天的 0 點
    public static (DateTime Start, DateTime End) RangeUtc(DateOnly from, DateOnly to)
    {
        if (!IsReasonable(from) || !IsReasonable(to))
            throw new DomainException($"開始與結束日期必填，且需介於 {MinDate:yyyy-MM-dd} 與 {MaxDate:yyyy-MM-dd} 之間");
        if (to < from) throw new DomainException("結束日期不可早於開始日期");
        return (StartOfDayUtc(from), StartOfDayUtc(to.AddDays(1)));
    }
}
