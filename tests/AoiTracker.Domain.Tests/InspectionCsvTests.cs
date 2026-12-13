using AoiTracker.Domain;
using AoiTracker.Domain.Csv;

namespace AoiTracker.Domain.Tests;

public class InspectionCsvTests
{
    private static readonly IReadOnlySet<string> Machines = new HashSet<string> { "AOI-01", "AOI-02" };
    private const string HeaderLine = "machine_code,panel_serial,inspected_at,verdict,defect_type";

    private static ParseOutcome Parse(params string[] dataLines) =>
        InspectionCsv.Parse(string.Join("\r\n", [HeaderLine, .. dataLines]), Machines);

    [Fact]
    public void 合法的OK與NG列都會被接受且時間轉成UTC()
    {
        var outcome = Parse(
            "AOI-01,P001,2026-12-13T08:15:02,OK,",
            "AOI-02,P002,2026-12-13T08:15:09,NG,Scratch");

        Assert.Empty(outcome.Errors);
        Assert.Equal(2, outcome.TotalRows);
        Assert.Equal(new DateTime(2026, 12, 13, 0, 15, 2, DateTimeKind.Utc), outcome.Rows[0].InspectedAtUtc);
        Assert.Equal(DateTimeKind.Utc, outcome.Rows[0].InspectedAtUtc.Kind);
        Assert.Null(outcome.Rows[0].DefectType);
        Assert.Equal(DefectType.Scratch, outcome.Rows[1].DefectType);
    }

    [Fact]
    public void 錯誤列略過並回報行號_其他列照常匯入()
    {
        var outcome = Parse(
            "AOI-01,P001,2026-12-13T08:00:00,OK,",
            "AOI-99,P002,2026-12-13T08:00:01,OK,",
            "AOI-01,P003,2026-12-13T08:00:02,NG,",
            "AOI-01,P004,2026/12/13 08:00:03,OK,",
            "AOI-01,P005,2026-12-13T08:00:04,OK,Scratch",
            "AOI-01,P006,2026-12-13T08:00:05,MAYBE,",
            "AOI-01,P007,2026-12-13T08:00:06,NG,Crack");

        Assert.Single(outcome.Rows);
        Assert.Equal(7, outcome.TotalRows);
        Assert.Equal([3, 4, 5, 6, 7, 8], outcome.Errors.Select(e => e.LineNumber));
        Assert.Contains("AOI-99", outcome.Errors[0].Reason);
    }

    [Fact]
    public void 缺少或錯誤的標題列整份拒絕()
    {
        var outcome = InspectionCsv.Parse("AOI-01,P001,2026-12-13T08:00:00,OK,", Machines);

        Assert.Empty(outcome.Rows);
        Assert.Single(outcome.Errors);
        Assert.Equal(1, outcome.Errors[0].LineNumber);
    }

    [Fact]
    public void 忽略BOM與空白列()
    {
        var content = "﻿" + HeaderLine + "\n\nAOI-01,P001,2026-12-13T08:00:00,OK,\n\n";

        var outcome = InspectionCsv.Parse(content, Machines);

        Assert.Single(outcome.Rows);
        Assert.Equal(1, outcome.TotalRows);
        Assert.Empty(outcome.Errors);
    }

    [Fact]
    public void 數字形式的缺陷類型不被接受()
    {
        var outcome = Parse("AOI-01,P001,2026-12-13T08:00:00,NG,2");

        Assert.Empty(outcome.Rows);
        Assert.Single(outcome.Errors);
    }
}
