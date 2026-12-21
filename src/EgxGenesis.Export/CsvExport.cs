using System.Text;

namespace EgxGenesis.Export;

/// <summary>CSV export with formula injection neutralised (#102): every cell is quoted,
/// embedded quotes are doubled, and a leading =, +, -, @, tab or CR gets a ' prefix.</summary>
public static class CsvExport
{
    public static string EscapeCell(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    public static byte[] ToCsv(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string?>> rows)
    {
        var lines = new List<string> { string.Join(",", headers.Select(EscapeCell)) };
        foreach (var row in rows)
            lines.Add(string.Join(",", row.Select(EscapeCell)));
        return Encoding.UTF8.GetBytes(string.Join("\n", lines));
    }
}
