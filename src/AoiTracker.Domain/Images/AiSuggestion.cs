using System.Text.Json;

namespace AoiTracker.Domain.Images;

/// <summary>視覺模型回傳的內容不合格式。這不是使用者的錯，所以不是 DomainException（那會變成 400）。</summary>
public sealed class AiResponseException(string message) : Exception(message);

/// <summary>
/// 視覺模型的初判建議。只是建議：不會改變面板的複判狀態，最後由品保人員決定。
/// </summary>
public sealed record AiSuggestion
{
    public const int MaxReasonLength = 500;

    /// <summary>建議的複判結果：ConfirmedDefect（真不良）或 FalseCall（疑似誤判）。</summary>
    public ReviewStatus Verdict { get; }
    /// <summary>疑似的缺陷類型；判斷為誤判、畫面上看不出缺陷時是 null。</summary>
    public DefectType? DefectType { get; }
    /// <summary>0～1。模型自己報的信心，沒有校準過，只能當參考。</summary>
    public double Confidence { get; }
    public string Reason { get; }

    private AiSuggestion(ReviewStatus verdict, DefectType? defectType, double confidence, string reason)
    {
        Verdict = verdict;
        DefectType = defectType;
        Confidence = confidence;
        Reason = reason;
    }

    public static AiSuggestion Create(ReviewStatus verdict, DefectType? defectType, double confidence, string? reason)
    {
        if (verdict is not (ReviewStatus.ConfirmedDefect or ReviewStatus.FalseCall))
            throw new AiResponseException($"建議的結果只能是 ConfirmedDefect 或 FalseCall：{verdict}");
        if (verdict == ReviewStatus.ConfirmedDefect && defectType is null)
            throw new AiResponseException("建議為真不良時必須指出缺陷類型");
        if (double.IsNaN(confidence) || confidence is < 0 or > 1)
            throw new AiResponseException($"信心值必須介於 0 與 1：{confidence}");

        // 理由是模型寫的自由文字，太長就截斷，不值得為此把整次初判當成失敗
        var trimmed = (reason ?? "").Trim();
        var clipped = trimmed.Length > MaxReasonLength ? trimmed[..MaxReasonLength] : trimmed;
        return new AiSuggestion(verdict, defectType, Math.Round(confidence, 4), clipped);
    }

    /// <summary>
    /// 解析模型回傳的 JSON：<c>{"verdict":"FalseCall","defectType":null,"confidence":0.7,"reason":"..."}</c>。
    /// 列舉一律只認名稱，跟 CSV 匯入同一個理由：<c>Enum.TryParse("2")</c> 會把數字當成合法值。
    /// </summary>
    public static AiSuggestion FromModelJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new AiResponseException("回應不是 JSON 物件");

            var verdict = ParseName<ReviewStatus>(Text(root, "verdict"), field: "verdict")
                ?? throw new AiResponseException("缺少 verdict");
            var defectType = ParseName<DefectType>(Text(root, "defectType"), field: "defectType");
            var confidence = root.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number
                ? c.GetDouble()
                : throw new AiResponseException("缺少 confidence 或不是數字");
            return Create(verdict: verdict, defectType: defectType, confidence: confidence, reason: Text(root, "reason"));
        }
        catch (JsonException e)
        {
            throw new AiResponseException($"回應不是合法的 JSON：{e.Message}");
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static T? ParseName<T>(string? text, string field) where T : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Equals("None", StringComparison.OrdinalIgnoreCase)) return null;
        var name = Enum.GetNames<T>().FirstOrDefault(n => n.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new AiResponseException($"{field} 不是合法值：{text}");
        return Enum.Parse<T>(name);
    }
}
