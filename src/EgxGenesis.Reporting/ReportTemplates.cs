using System.Globalization;
using System.Xml.Linq;
using EgxGenesis.Themes;

namespace EgxGenesis.Reporting;

public sealed record ViewField(string Name, string Type);

public sealed record ReportTheme(
    string Font, string Primary, string Text, string Surface,
    string Border, string CornerRadius, bool RightToLeft = false)
{
    public static ReportTheme Default { get; } = new(
        ThemeDefinition.Default.Font, ThemeDefinition.Default.Primary,
        ThemeDefinition.Default.Text, ThemeDefinition.Default.Surface,
        "#cbd5e1", ThemeDefinition.Default.CornerRadius);

    public static ReportTheme FromDefinition(ThemeDefinition theme, bool rightToLeft) =>
        new(theme.Font, theme.Primary, theme.Text, theme.Surface, "#cbd5e1", theme.CornerRadius, rightToLeft);
}

public enum ReportTemplate { List, GroupedList, Summary, FormLetter }

// Issue #401: plain .trdx XML from the Reporting View's readable fields. No Telerik assembly is
// needed to author the starter layout; the platform binds the data source at run time.
public static class ReportTemplates
{
    private const string PageWidth = "7.27in";
    private const double ContentWidth = 7.27;

    public static string Generate(ReportTemplate template, string view,
        IReadOnlyList<ViewField> fields, ReportTheme? theme = null)
    {
        if (!ReportDefinitionParser.IsReportingViewKey(view))
            throw new ArgumentException("The Report view key is invalid.", nameof(view));
        if (fields.Count == 0)
            throw new ArgumentException("A Report template needs at least one field.", nameof(fields));
        theme ??= ReportTheme.Default;

        var align = theme.RightToLeft ? "Right" : "Left";
        if (theme.RightToLeft)
            fields = fields.Reverse().ToArray();

        var root = new XElement("Report",
            new XAttribute("Width", PageWidth),
            new XAttribute("Name", view),
            theme.RightToLeft ? new XAttribute("Culture", "ar-EG") : null,
            new XElement("Style",
                new XAttribute("Color", theme.Text),
                new XAttribute("TextAlign", align),
                new XElement("Font", new XAttribute("Name", theme.Font), new XAttribute("Size", "10pt")),
                new XElement("Padding",
                    new XAttribute("Left", "4pt"), new XAttribute("Right", "4pt"),
                    new XAttribute("Top", "2pt"), new XAttribute("Bottom", "2pt"))),
            new XElement("PageHeaderSection",
                new XAttribute("Name", "pageHeaderSection"),
                new XAttribute("Height", "0.45in"),
                new XElement("Items",
                    Box("title", "0in", "0.05in", PageWidth, "0.32in",
                        $"={Quote(view)}", theme, align, bold: true, size: "14pt", color: theme.Primary))),
            new XElement("PageFooterSection",
                new XAttribute("Name", "pageFooterSection"),
                new XAttribute("Height", "0.3in"),
                new XElement("Items",
                    Box("page_info", "0in", "0.02in", PageWidth, "0.25in",
                        "=PageNumber + \" / \" + PageCount", theme, align, size: "8pt"))));

        var width = ColumnWidth(fields.Count);
        var (groups, items) = BuildBody(template, fields, width, theme, align);
        root.Add(new XElement("Items", items));
        root.Add(new XElement("Groups", groups));
        return root.ToString();
    }

    private static (XElement[] Groups, XElement[] Items) BuildBody(ReportTemplate template,
        IReadOnlyList<ViewField> fields, string width, ReportTheme theme, string align)
    {
        switch (template)
        {
            case ReportTemplate.List:
                return (
                    [new XElement("Group",
                        new XAttribute("Name", "listGroup"),
                        new XElement("GroupHeader", HeaderRow(fields, width, theme, align)))],
                    [DetailRow(fields, width, theme, align)]);

            case ReportTemplate.GroupedList:
            {
                var groupField = fields.FirstOrDefault(f => IsText(f.Type)) ?? fields[0];
                var header = new XElement("GroupHeaderSection",
                    new XAttribute("PrintOnEveryPage", "True"),
                    new XAttribute("Height", "0.65in"),
                    new XAttribute("Name", "groupHeaderSection"),
                    new XElement("Items",
                        Box($"group_value_{groupField.Name}", "0in", "0in", PageWidth, "0.32in",
                            $"=Fields.{groupField.Name}", theme, align, bold: true, background: theme.Border),
                        HeaderCells(fields, width, theme, align, top: "0.33in")));
                return (
                    [new XElement("Group",
                        new XAttribute("Name", $"group_by_{groupField.Name}"),
                        new XElement("GroupHeader", header),
                        new XElement("Groupings",
                            new XElement("Grouping", new XAttribute("Expression", $"=Fields.{groupField.Name}"))),
                        new XElement("Sortings",
                            new XElement("Sorting",
                                new XAttribute("Expression", $"=Fields.{groupField.Name}"),
                                new XAttribute("Direction", "Asc"))))],
                    [DetailRow(fields, width, theme, align)]);
            }

            case ReportTemplate.Summary:
                return (
                    [new XElement("Group",
                        new XAttribute("Name", "summaryGroup"),
                        new XElement("GroupHeader", HeaderRow(fields, width, theme, align)),
                        new XElement("GroupFooter", TotalsRow(fields, width, theme, align)))],
                    []);

            case ReportTemplate.FormLetter:
                return ([], [FormRow(fields, theme, align)]);

            default:
                throw new ArgumentOutOfRangeException(nameof(template), template, null);
        }
    }

    private static XElement FormRow(IReadOnlyList<ViewField> fields, ReportTheme theme, string align)
    {
        var items = new List<XElement>();
        var top = 0.1;
        foreach (var field in fields)
        {
            var topIn = Inches(top);
            var labelLeft = theme.RightToLeft ? "5.47in" : "0in";
            var valueLeft = theme.RightToLeft ? "0in" : "2in";
            items.Add(Box($"label_{field.Name}", labelLeft, topIn, "1.8in", "0.32in",
                $"={Quote(field.Name)}", theme, "Right", bold: true));
            items.Add(Box($"value_{field.Name}", valueLeft, topIn, "5.27in", "0.32in",
                $"=Fields.{field.Name}", theme, align, background: theme.Surface));
            top += 0.4;
        }
        return new XElement("DetailSection",
            new XAttribute("PageBreak", "After"),
            new XAttribute("Height", Inches(top + 0.1)),
            new XAttribute("Name", "detailSection"),
            new XElement("Items", items));
    }

    private static XElement HeaderRow(IReadOnlyList<ViewField> fields, string width,
        ReportTheme theme, string align) =>
        new("GroupHeaderSection",
            new XAttribute("PrintOnEveryPage", "True"),
            new XAttribute("Height", "0.3in"),
            new XAttribute("Name", "columnHeaderSection"),
            new XElement("Items", HeaderCells(fields, width, theme, align, "0in")));

    private static List<XElement> HeaderCells(IReadOnlyList<ViewField> fields, string width,
        ReportTheme theme, string align, string top)
    {
        var left = 0.0;
        var boxes = new List<XElement>();
        foreach (var field in fields)
        {
            boxes.Add(Box($"header_{field.Name}", Inches(left), top, width, "0.3in",
                $"={Quote(field.Name)}", theme, IsNumeric(field.Type) && !theme.RightToLeft ? "Right" : align,
                bold: true, color: theme.Surface, background: theme.Primary));
            left += ContentWidth / fields.Count;
        }
        return boxes;
    }

    private static XElement DetailRow(IReadOnlyList<ViewField> fields, string width,
        ReportTheme theme, string align)
    {
        var left = 0.0;
        var boxes = new List<XElement>();
        foreach (var field in fields)
        {
            boxes.Add(Box($"cell_{field.Name}", Inches(left), "0in", width, "0.3in",
                $"=Fields.{field.Name}", theme, IsNumeric(field.Type) && !theme.RightToLeft ? "Right" : align));
            left += ContentWidth / fields.Count;
        }
        return new XElement("DetailSection",
            new XAttribute("Height", "0.32in"),
            new XAttribute("Name", "detailSection"),
            new XElement("Items", boxes));
    }

    private static XElement TotalsRow(IReadOnlyList<ViewField> fields, string width,
        ReportTheme theme, string align)
    {
        var left = 0.0;
        var boxes = new List<XElement>();
        foreach (var field in fields)
        {
            var expression = IsNumeric(field.Type) ? $"=Sum(Fields.{field.Name})" : "";
            boxes.Add(Box($"total_{field.Name}", Inches(left), "0in", width, "0.32in",
                expression, theme, IsNumeric(field.Type) && !theme.RightToLeft ? "Right" : align,
                bold: true, background: theme.Border));
            left += ContentWidth / fields.Count;
        }
        boxes.Add(Box("summary_count", "0in", "0.38in", "2in", "0.3in",
            "=Count()", theme, align, bold: true));
        return new XElement("GroupFooterSection",
            new XAttribute("Height", "0.75in"),
            new XAttribute("Name", "totalsFooterSection"),
            new XElement("Items", boxes));
    }

    private static XElement Box(string name, string left, string top, string width, string height,
        string value, ReportTheme theme, string align, bool bold = false,
        string? size = null, string? color = null, string? background = null) =>
        new("TextBox",
            new XAttribute("Width", width),
            new XAttribute("Height", height),
            new XAttribute("Left", left),
            new XAttribute("Top", top),
            new XAttribute("Value", value),
            new XAttribute("Name", name),
            new XElement("Style",
                background is null ? null : new XAttribute("BackgroundColor", background),
                color is null ? null : new XAttribute("Color", color),
                new XAttribute("TextAlign", align),
                new XElement("Font",
                    new XAttribute("Name", theme.Font),
                    new XAttribute("Size", size ?? "10pt"),
                    bold ? new XAttribute("Bold", "True") : null)));

    private static bool IsNumeric(string type) => type.ToLowerInvariant() is
        "number" or "decimal" or "int" or "integer" or "long" or "double" or "float" or "currency";

    private static bool IsText(string type) => type.ToLowerInvariant() is "string" or "text" or "localisedtext";

    private static string ColumnWidth(int count) =>
        (ContentWidth / count).ToString("0.###", CultureInfo.InvariantCulture) + "in";

    private static string Inches(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture) + "in";

    private static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
}
