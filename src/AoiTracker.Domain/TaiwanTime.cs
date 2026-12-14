namespace AoiTracker.Domain;

// 台灣沒有夏令時間，固定 UTC+8
public static class TaiwanTime
{
    // 報表在 SQL 裡用 AddHours 算台灣日期，所以另外提供整數的小時數
    public const int UtcOffsetHours = 8;
    private static readonly TimeSpan Offset = TimeSpan.FromHours(UtcOffsetHours);

    public static DateTime ToUtc(DateTime taiwanLocal) =>
        DateTime.SpecifyKind(taiwanLocal - Offset, DateTimeKind.Utc);

    public static DateTime StartOfDayUtc(DateOnly taiwanDate) => ToUtc(taiwanDate.ToDateTime(TimeOnly.MinValue));

    // 回傳 [Start, End)，End 是 to 隔天的 0 點
    public static (DateTime Start, DateTime End) RangeUtc(DateOnly from, DateOnly to)
    {
        if (to < from) throw new DomainException("結束日期不可早於開始日期");
        return (StartOfDayUtc(from), StartOfDayUtc(to.AddDays(1)));
    }
}
