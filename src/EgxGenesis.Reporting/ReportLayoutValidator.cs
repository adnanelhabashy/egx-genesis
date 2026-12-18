using System.Xml;
using System.Xml.Linq;

namespace EgxGenesis.Reporting;

// Creator-authored .trdx layouts must read only the Report's Reporting View: TelerikReportingAdapter
// sets report.DataSource itself. Reject embedded data sources, connection strings, SQL and sub-report
// or external resource references before Telerik ever deserializes the XML.
public static class ReportLayoutValidator
{
    public const string UnsafeLayoutCode = "report_layout_unsafe";

    private static readonly HashSet<string> ForbiddenElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "SqlDataSource", "WebServiceDataSource", "GraphQLDataSource", "ObjectDataSource",
        "CsvDataSource", "JsonDataSource", "XmlDataSource", "EntityDataSource",
        "DataSource", "DataSources", "ConnectionInfo", "ConnectionString",
        "SubReport", "UriReportSource", "XmlReportSource", "InstanceReportSource", "ReportSource",
    };

    private static readonly HashSet<string> ForbiddenAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DataSource", "DataSourceName", "ConnectionString", "SelectCommand", "CommandText",
        "ReportSource", "ReportSourceName", "Uri", "ResourceUri",
    };

    public static string? Validate(string layout)
    {
        if (string.IsNullOrWhiteSpace(layout) || layout.Length > 1_000_000)
            return UnsafeLayoutCode;

        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1_000_000,
            };
            using var reader = XmlReader.Create(new StringReader(layout), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return UnsafeLayoutCode;
        }

        if (doc.Root is not { } root || root.Name.LocalName != "Report")
            return UnsafeLayoutCode;

        foreach (var element in doc.Descendants())
        {
            if (ForbiddenElements.Contains(element.Name.LocalName))
                return UnsafeLayoutCode;
            if (IsExternal(element.Value))
                return UnsafeLayoutCode;
        }

        foreach (var attribute in doc.Descendants().SelectMany(e => e.Attributes()))
        {
            if (attribute.IsNamespaceDeclaration)
                continue;
            if (ForbiddenAttributes.Contains(attribute.Name.LocalName))
                return UnsafeLayoutCode;
            if (IsExternal(attribute.Value))
                return UnsafeLayoutCode;
        }

        return null;
    }

    private static bool IsExternal(string value) =>
        value.Contains("://", StringComparison.OrdinalIgnoreCase)
        || value.Contains("file:", StringComparison.OrdinalIgnoreCase)
        || value.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
        || value.Contains("SELECT ", StringComparison.OrdinalIgnoreCase)
        || value.Contains("INSERT ", StringComparison.OrdinalIgnoreCase)
        || value.Contains("DELETE ", StringComparison.OrdinalIgnoreCase)
        || value.Contains("UPDATE ", StringComparison.OrdinalIgnoreCase);
}
