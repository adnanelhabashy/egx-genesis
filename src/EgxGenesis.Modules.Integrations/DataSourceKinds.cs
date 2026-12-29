using System.Text.Json;
using EgxGenesis.Modules.Integrations.Connectors;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The built-in Data Source kinds (#485): the setting keys each one defines, and the one
/// check of a kind with its settings, made by the parser that kind's connector uses.</summary>
public static class DataSourceKinds
{
    public const string Postgres = "postgres";
    public const string Oracle = "oracle";
    public const string SqlServer = "sqlserver";
    public const string Rest = "rest";
    public const string Smtp = "smtp";

    /// <summary>False for an unknown kind, a key the kind does not define, a value of the wrong JSON
    /// type, or settings the connector's parser refuses. The parsers ignore unknown keys and
    /// badly typed optional ones, so those are refused here: a credential pasted into the
    /// settings is never stored.</summary>
    internal static bool Accepts(string kind, string settings)
    {
        string[]? keys = kind switch
        {
            Postgres or Oracle => ["host", "port", "database", "username"],
            SqlServer => ["server", "port", "database", "username"],
            Rest => ["host", "scheme", "port", "basePath", "authHeader", "authScheme"],
            Smtp => ["host", "port", "from", "username", "allowedRecipientDomains"],
            _ => null,
        };
        if (keys is null) return false;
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
