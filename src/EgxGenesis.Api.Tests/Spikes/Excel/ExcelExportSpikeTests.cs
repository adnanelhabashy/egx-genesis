using System.Data;

namespace EgxGenesis.Api.Tests.Spikes.Excel;

/// <summary>
/// Phase 0 gate P9 (issue #50): server-side Excel export with ClosedXML
/// (MIT; EPPlus and Aspose are excluded by ADR-0050). The exported shape
/// mirrors what a Grid export will receive from Records (ADR-0036, ADR-0043):
/// a flat table of Arabic-headed Business Record fields. The test reopens the
/// produced workbook — it asserts on the file ClosedXML wrote, not on
/// in-memory objects.
/// </summary>
public sealed class ExcelExportSpikeTests
{
    private static DataTable SampleDisclosures()
    {
        var table = new DataTable();
        table.Columns.Add("الشركة", typeof(string));
        table.Columns.Add("عدد الصفقات", typeof(int));
        table.Columns.Add("القيمة (ج.م)", typeof(decimal));
        table.Rows.Add("الهرم للأوراق المالية", 152, 3_250_000m);
        table.Rows.Add("الوادي لصناعة السكر", 210, 5_102_750.5m);
        return table;
    }

    [Fact]
    public void Produces_a_valid_xlsx_package()
    {
        var bytes = EgxGenesis.Export.ExcelExport.ToXlsx(SampleDisclosures(), "الإفصاحات");

        // An .xlsx is a zip package; the local-file-header magic proves a
        // real package came out, not just serialized XML.
        Assert.True(bytes.Length > 0);
        Assert.Equal(0x50, bytes[0]);
        Assert.Equal(0x4B, bytes[1]);
    }

    [Fact]
    public void Round_trips_Arabic_headers_and_values()
    {
        var bytes = EgxGenesis.Export.ExcelExport.ToXlsx(SampleDisclosures(), "الإفصاحات");

        using var stream = new MemoryStream(bytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(stream);
        var sheet = workbook.Worksheet("الإفصاحات");

        Assert.Equal("الشركة", sheet.Cell(1, 1).GetString());
        Assert.Equal("عدد الصفقات", sheet.Cell(1, 2).GetString());
        Assert.Equal("القيمة (ج.م)", sheet.Cell(1, 3).GetString());
        Assert.Equal("الهرم للأوراق المالية", sheet.Cell(2, 1).GetString());
        Assert.Equal("الوادي لصناعة السكر", sheet.Cell(3, 1).GetString());
    }

    [Fact]
    public void Sheet_reads_right_to_left()
    {
        var bytes = EgxGenesis.Export.ExcelExport.ToXlsx(SampleDisclosures(), "الإفصاحات");

        using var stream = new MemoryStream(bytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(stream);
        Assert.True(workbook.Worksheet("الإفصاحات").RightToLeft);
    }

    [Fact]
    public void Numbers_stay_numeric_cells()
    {
        var bytes = EgxGenesis.Export.ExcelExport.ToXlsx(SampleDisclosures(), "الإفصاحات");

        using var stream = new MemoryStream(bytes);
        using var workbook = new ClosedXML.Excel.XLWorkbook(stream);
        var sheet = workbook.Worksheet("الإفصاحات");

        Assert.Equal(152, sheet.Cell(2, 2).GetValue<double>());
        Assert.Equal(5_102_750.5m, sheet.Cell(3, 3).GetValue<decimal>());
    }
}
