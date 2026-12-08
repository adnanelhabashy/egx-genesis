using System.Data;
using ClosedXML.Excel;

namespace EgxGenesis.Export;

/// <summary>
/// Server-side Excel export through ClosedXML (ADR-0043, ADR-0050: EPPlus
/// and Aspose are excluded). Exports run on the server through Records so
/// isolation and Partner scoping always apply; this Phase 0 slice proves the
/// writer itself: Arabic headers and values survive the round trip, numbers
/// stay numeric cells, and sheets read right-to-left for Arabic users.
/// </summary>
public static class ExcelExport
{
    /// <summary>Writes the flat table to an in-memory .xlsx workbook.</summary>
    public static byte[] ToXlsx(DataTable table, string sheetName)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(table, sheetName);

        // Arabic reads right-to-left, including spreadsheets.
        sheet.RightToLeft = true;
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}
