using System.Text.Json;
using EgxGenesis.Modules.Integrations.Connectors;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The built-in Data Source kinds (#485): the setting keys each one defines, and the one
/// check of a kind with its settings, made by the parser that kind's connector uses. Any other
/// kind is the key of a connector plugin (#468).</summary>
public static class DataSourceKinds
{
    public const string Postgres = "postgres";
    public const string Oracle = "oracle";
    public const string SqlServer = "sqlserver";
    public const string Rest = "rest";
    public const string Smtp = "smtp";

    public static bool IsBuiltIn(string kind) => kind is Postgres or Oracle or SqlServer or Rest or Smtp;

    /// <summary>False for a key the kind does not define, a value of the wrong JSON type, or settings
    /// the connector's parser refuses. The parsers ignore unknown keys and badly typed optional
    /// ones, so those are refused here: a credential pasted into the settings is never stored.
    /// A plugin kind takes only <c>{}</c>: the Plugin Manifest declares no setting keys to check
    /// against (#468).</summary>
    internal static bool Accepts(string kind, string settings)
    {
        if (!IsBuiltIn(kind))
        {
            using var plugin = JsonDocument.Parse(settings);
            return plugin.RootElement.ValueKind == JsonValueKind.Object
                && !plugin.RootElement.EnumerateObject().Any();
        }
        string[] keys = kind switch
        {
            Postgres or Oracle => ["host", "port", "database", "username"],
            SqlServer => ["server", "port", "database", "username"],
            Rest => ["host", "scheme", "port", "basePath", "authHeader", "authScheme"],
            Smtp => ["host", "port", "from", "username", "allowedRecipientDomains"],
            _ => [],
        };
        var parsed = kind switch
        {
            SqlServer => SqlServerSourceSettings.TryParse(settings, out _, out _),
            Rest => RestSourceSettings.TryParse(settings, out _, out _),
            Smtp => SmtpSourceSettings.TryParse(settings, out _, out _),
            _ => SourceSettings.TryParse(settings, out _, out _),
        };
        if (!parsed) return false;

        using var document = JsonDocument.Parse(settings);
        return document.RootElement.EnumerateObject().All(property => keys.Contains(property.Name)
            && property.Name switch
            {
                "port" => property.Value.ValueKind == JsonValueKind.Number,
                "allowedRecipientDomains" => property.Value.ValueKind == JsonValueKind.Array
                    && property.Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
                _ => property.Value.ValueKind == JsonValueKind.String,
            });
    }
}
