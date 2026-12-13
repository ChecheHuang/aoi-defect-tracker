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

    /// <summary>台灣某一天的開始時刻（換成 UTC），用於日期區間查詢。</summary>
    public static DateTime StartOfDayUtc(DateOnly taiwanDate) => ToUtc(taiwanDate.ToDateTime(TimeOnly.MinValue));
}
