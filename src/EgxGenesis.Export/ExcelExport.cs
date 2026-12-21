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

    /// <summary>Writes every string cell as text, never as a formula (#102), so a value
    /// like <c>=HYPERLINK(...)</c> stays literal data.</summary>
    public static byte[] ToXlsxText(DataTable table, string sheetName)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(sheetName);
        for (var column = 0; column < table.Columns.Count; column++)
            sheet.Cell(1, column + 1).Value = table.Columns[column].ColumnName;
        for (var row = 0; row < table.Rows.Count; row++)
            for (var column = 0; column < table.Columns.Count; column++)
            {
                var value = table.Rows[row][column];
                var cell = sheet.Cell(row + 2, column + 1);
                switch (value)
                {
                    case null or DBNull:
                        break;
                    case string text:
                        cell.Value = text;
                        break;
                    case bool flag:
                        cell.Value = flag;
                        break;
                    case int number:
                        cell.Value = number;
                        break;
                    case long number:
                        cell.Value = number;
                        break;
                    case decimal number:
                        cell.Value = number;
                        break;
                    case double number:
                        cell.Value = number;
                        break;
                    case DateTime timestamp:
                        cell.Value = timestamp;
                        break;
                    default:
                        cell.Value = value.ToString() ?? "";
                        break;
                }
            }

        sheet.RightToLeft = true;
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}
