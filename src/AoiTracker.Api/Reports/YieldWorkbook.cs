using AoiTracker.Domain.Reports;
using ClosedXML.Excel;

namespace AoiTracker.Api.Reports;

/// <summary>把良率與缺陷分佈寫成 Excel（F7）。數字直接取自 YieldCalculator，確保跟 API 一致。</summary>
public static class YieldWorkbook
{
    private const string PercentFormat = "0.00%";

    public static byte[] Build(
        DateOnly from, DateOnly to,
        IReadOnlyList<YieldSummary> byDay, IReadOnlyList<YieldSummary> byMachine, IReadOnlyList<DefectCount> defects)
    {
        using var workbook = new XLWorkbook();
        var title = $"{from:yyyy-MM-dd} ～ {to:yyyy-MM-dd}（台灣時間）";

        WriteYieldSheet(workbook.AddWorksheet("良率-依日"), title: title, groupHeader: "日期", rows: byDay);
        WriteYieldSheet(workbook.AddWorksheet("良率-依機台"), title: title, groupHeader: "機台", rows: byMachine);
        WriteDefectSheet(workbook.AddWorksheet("缺陷分佈"), title: title, defects: defects);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void WriteYieldSheet(IXLWorksheet sheet, string title, string groupHeader, IReadOnlyList<YieldSummary> rows)
    {
        sheet.Cell(1, 1).Value = title;
        string[] headers = [groupHeader, "總片數", "AOI OK", "AOI NG", "待複判", "真不良", "誤判", "AOI 良率", "實際良率", "誤判率"];
        WriteHeader(sheet: sheet, row: 2, headers: headers);

        foreach (var (summary, index) in rows.Select((s, i) => (s, i)))
        {
            var r = index + 3;
            sheet.Cell(r, 1).Value = summary.Group;
            sheet.Cell(r, 2).Value = summary.Total;
            sheet.Cell(r, 3).Value = summary.AoiOk;
            sheet.Cell(r, 4).Value = summary.AoiNg;
            sheet.Cell(r, 5).Value = summary.Pending;
            sheet.Cell(r, 6).Value = summary.ConfirmedDefect;
            sheet.Cell(r, 7).Value = summary.FalseCall;
            sheet.Cell(r, 8).Value = summary.AoiYield;
            sheet.Cell(r, 9).Value = summary.ActualYield;
            sheet.Cell(r, 10).Value = summary.FalseCallRate is { } rate ? rate : Blank.Value;
        }

        sheet.Range(3, 8, Math.Max(3, rows.Count + 2), 10).Style.NumberFormat.Format = PercentFormat;
        sheet.Columns().AdjustToContents();
    }

    private static void WriteDefectSheet(IXLWorksheet sheet, string title, IReadOnlyList<DefectCount> defects)
    {
        sheet.Cell(1, 1).Value = title;
        WriteHeader(sheet: sheet, row: 2, headers: ["缺陷類型", "片數"]);

        foreach (var (defect, index) in defects.Select((d, i) => (d, i)))
        {
            sheet.Cell(index + 3, 1).Value = defect.DefectType.ToString();
            sheet.Cell(index + 3, 2).Value = defect.Count;
        }
        sheet.Columns().AdjustToContents();
    }

    private static void WriteHeader(IXLWorksheet sheet, int row, IReadOnlyList<string> headers)
    {
        foreach (var (header, index) in headers.Select((h, i) => (h, i)))
            sheet.Cell(row, index + 1).Value = header;
        sheet.Row(row).Style.Font.Bold = true;
    }
}
