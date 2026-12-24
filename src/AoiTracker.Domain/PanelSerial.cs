using System.Text.RegularExpressions;

namespace AoiTracker.Domain;

/// <summary>
/// 面板序號的格式：CSV 匯入驗證與收件夾的影像檔名用同一條規則。
/// 檔名要拿序號當開頭，所以字元限制在檔名裡安全、又不會跟影像檔名的分隔符號（<c>#</c>）搞混的範圍。
/// </summary>
public static partial class PanelSerial
{
    public const int MaxLength = 30;

    /// <summary>給其他規則（例如影像檔名）組合用的正規表示式片段。</summary>
    public const string Pattern = "[A-Za-z0-9._-]{1,30}";

    public const string Rule = "面板序號必填，最多 30 字，只能有英數字與 . _ -";

    [GeneratedRegex("^" + Pattern + "$")]
    private static partial Regex WholePattern();

    public static bool IsValid(string serial) => WholePattern().IsMatch(serial);
}
