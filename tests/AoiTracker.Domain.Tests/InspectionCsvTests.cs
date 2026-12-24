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

    [Theory]
    [InlineData("0001-01-01T00:00:00")]
    [InlineData("1999-12-31T23:59:59")]
    [InlineData("9999-12-31T23:59:59")]
    public void 不合理的檢測時間只算那一列錯_其他列照常匯入(string inspectedAt)
    {
        // 0001-01-01 是很多程式的日期預設值，機台軟體出錯時真的會輸出它
        var outcome = Parse($"AOI-01,P001,{inspectedAt},OK,", "AOI-01,P002,2026-12-13T08:15:02,OK,");

        Assert.Equal(2, Assert.Single(outcome.Errors).LineNumber);
        Assert.Equal("P002", Assert.Single(outcome.Rows).PanelSerial);
    }

    [Theory]
    [InlineData("LOT_0001.A-2", true)]
    [InlineData("P 001", false)]
    [InlineData("P#001", false)]
    [InlineData("面板001", false)]
    [InlineData("", false)]
    [InlineData("P012345678901234567890123456789", false)]
    public void 面板序號只能有英數字與點底線連字號_最多30字(string serial, bool valid)
    {
        Assert.Equal(valid, PanelSerial.IsValid(serial));
    }

    [Fact]
    public void CSV的面板序號不合規則_那一列算錯()
    {
        var outcome = InspectionCsv.Parse(
            "machine_code,panel_serial,inspected_at,verdict,defect_type\nAOI-01,P#1,2026-12-13T08:00:00,OK,\n", new HashSet<string> { "AOI-01" });

        Assert.Contains("面板序號", Assert.Single(outcome.Errors).Reason);
    }

    [Fact]
    public void 面板序號一律轉成大寫()
    {
        var outcome = Parse("AOI-01,p001,2026-12-13T08:15:02,OK,");

        Assert.Equal("P001", Assert.Single(outcome.Rows).PanelSerial);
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
