namespace AoiTracker.Domain;

/// <summary>
/// 台灣時間（UTC+8，無夏令時間）與 UTC 的換算。
/// 資料庫一律存 UTC；CSV 輸入與報表分日都以台灣時間為準（spec §9）。
/// </summary>
public static class TaiwanTime
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    public static DateTime ToUtc(DateTime taiwanLocal) =>
        DateTime.SpecifyKind(taiwanLocal - Offset, DateTimeKind.Utc);

    public static DateOnly DateOf(DateTime utc) => DateOnly.FromDateTime(utc + Offset);

    /// <summary>台灣某一天的開始時刻（換成 UTC）。</summary>
    public static DateTime StartOfDayUtc(DateOnly taiwanDate) => ToUtc(taiwanDate.ToDateTime(TimeOnly.MinValue));

    /// <summary>台灣日期區間（含頭含尾）換成 UTC 的半開區間 [Start, End)，查詢時用 &gt;= Start 且 &lt; End。</summary>
    public static (DateTime Start, DateTime End) RangeUtc(DateOnly from, DateOnly to)
    {
        if (to < from) throw new DomainException("結束日期不可早於開始日期");
        return (StartOfDayUtc(from), StartOfDayUtc(to.AddDays(1)));
    }
}
