using System.Globalization;

namespace AoiTracker.Domain.Csv;

public sealed record InspectionRow(
    int LineNumber,
    string MachineCode,
    string PanelSerial,
    DateTime InspectedAtUtc,
    AoiVerdict Verdict,
    DefectType? DefectType);

public sealed record RowError(int LineNumber, string Reason);

public sealed record ParseOutcome(IReadOnlyList<InspectionRow> Rows, IReadOnlyList<RowError> Errors, int TotalRows);

public static class InspectionCsv
{
    public static readonly string[] Header = ["machine_code", "panel_serial", "inspected_at", "verdict", "defect_type"];

    public static ParseOutcome Parse(string content, IReadOnlySet<string> knownMachineCodes)
    {
        var lines = content.TrimStart('﻿')
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .ToList();

        if (lines.Count == 0 || !IsHeader(lines[0]))
            return new ParseOutcome([], [new RowError(1, $"第一列必須是標題：{string.Join(',', Header)}")], 0);

        var dataLines = lines
            .Select((text, index) => (Text: text, LineNumber: index + 1))
            .Skip(1)
            .Where(line => !string.IsNullOrWhiteSpace(line.Text))
            .ToList();

        var results = dataLines
            .Select(line => ParseLine(lineNumber: line.LineNumber, text: line.Text, knownMachineCodes: knownMachineCodes))
            .ToList();

        return new ParseOutcome(
            Rows: results.Where(r => r.Row is not null).Select(r => r.Row!).ToList(),
            Errors: results.Where(r => r.Error is not null).Select(r => r.Error!).ToList(),
            TotalRows: dataLines.Count);
    }

    private static bool IsHeader(string line) =>
        line.Split(',').Select(c => c.Trim().ToLowerInvariant()).SequenceEqual(Header);

    private static (InspectionRow? Row, RowError? Error) ParseLine(int lineNumber, string text, IReadOnlySet<string> knownMachineCodes)
    {
        var cells = text.Split(',').Select(c => c.Trim()).ToArray();
        RowError Fail(string reason) => new(lineNumber, reason);

        if (cells.Length != Header.Length)
            return (null, Fail($"欄位數應為 {Header.Length}，實際為 {cells.Length}"));

        // 序號一律轉大寫：SQL Server 預設不分大小寫、Oracle 分，不統一的話同一份檔案在兩邊的去重結果會不同
        var (machineCode, panelSerial, inspectedAt, verdictText, defectText) = (cells[0], cells[1].ToUpperInvariant(), cells[2], cells[3], cells[4]);

        if (!knownMachineCodes.Contains(machineCode))
            return (null, Fail($"未知的機台代碼：{machineCode}"));
        if (!PanelSerial.IsValid(panelSerial))
            return (null, Fail($"{PanelSerial.Rule}：{panelSerial}"));
        if (!DateTime.TryParseExact(inspectedAt, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return (null, Fail($"檢測時間格式錯誤（需為 yyyy-MM-ddTHH:mm:ss）：{inspectedAt}"));
        if (!TaiwanTime.IsReasonable(DateOnly.FromDateTime(local)))
            return (null, Fail($"檢測時間不合理（需介於 {TaiwanTime.MinDate:yyyy-MM-dd} 與 {TaiwanTime.MaxDate:yyyy-MM-dd} 之間）：{inspectedAt}"));

        var verdict = verdictText.ToUpperInvariant() switch
        {
            "OK" => AoiVerdict.Ok,
            "NG" => (AoiVerdict?)AoiVerdict.Ng,
            _ => null,
        };
        if (verdict is null)
            return (null, Fail($"判定只能是 OK 或 NG：{verdictText}"));

        if (verdict == AoiVerdict.Ok)
            return defectText.Length > 0
                ? (null, Fail("OK 片不應有缺陷類型"))
                : (new InspectionRow(lineNumber, machineCode, panelSerial, TaiwanTime.ToUtc(local), AoiVerdict.Ok, null), null);

        // 只接受名稱；Enum.TryParse 會把 "2" 這種數字也當成合法值
        var defectName = Enum.GetNames<DefectType>().FirstOrDefault(name => name.Equals(defectText, StringComparison.OrdinalIgnoreCase));
        if (defectName is null)
            return (null, Fail($"NG 片的缺陷類型必填，且需為 {string.Join('/', Enum.GetNames<DefectType>())}：{defectText}"));

        return (new InspectionRow(lineNumber, machineCode, panelSerial, TaiwanTime.ToUtc(local), AoiVerdict.Ng, Enum.Parse<DefectType>(defectName)), null);
    }
}
