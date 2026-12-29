using System.Globalization;
using System.Text;
using System.Text.Json;

namespace EgxGenesis.Modules.Integrations.Connectors;

/// <summary>The Data Source <c>settings</c> keys for the REST kind (#94): <c>host</c>,
/// <c>scheme</c> (http or https), <c>port</c> and optional <c>basePath</c> fix the request
/// target; <c>authHeader</c> (default <c>Authorization</c>) and <c>authScheme</c> (default
/// <c>Bearer</c>) name the single header the secret travels in. The secret is resolved by
/// the source's <c>secret_reference</c>.</summary>
internal sealed record RestSourceSettings(
    string Host, string Scheme, int Port, string BasePath, string AuthHeader, string AuthScheme)
{
    public static bool TryParse(string json, out RestSourceSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Data Source settings must be a JSON object.";
                return false;
            }
            string? String(string property) =>
                root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;

            var host = String("host");
            var scheme = String("scheme");
            if (string.IsNullOrWhiteSpace(host) || scheme is not ("http" or "https")
                || !root.TryGetProperty("port", out var portElement)
                || portElement.ValueKind != JsonValueKind.Number || !portElement.TryGetInt32(out var port) || port is < 1 or > 65535)
            {
                error = "Data Source settings must contain host, scheme (http or https) and port.";
                return false;
            }
            var basePath = String("basePath")?.TrimEnd('/') ?? "";
            settings = new RestSourceSettings(host.Trim(), scheme, port, basePath,
                String("authHeader")?.Trim() is { Length: > 0 } header ? header : "Authorization",
                String("authScheme")?.Trim() ?? "Bearer");
            return true;
        }
        catch (JsonException)
        {
            error = "Data Source settings must be a JSON object.";
            return false;
        }
    }
}

/// <summary>The REST kind (#94, ADR-0024): fixed method, path template and query keys, every
/// input percent-encoded into its own path segment, and every request sent through
/// <see cref="IEgressGuard.SendAsync"/> — so the allowlisted host is checked, the connection
/// is pinned to the checked address and no redirect is ever followed. A 3xx answer is
/// refused; the secret is sent only to the checked host and port.</summary>
public sealed class RestConnector(IEgressGuard egress, IDataSources dataSources, ISecretStore secrets)
    : IDataSourceConnector
{
    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        // The REST rules are source-independent: refuse a bad Operation before any lookup.
        var errors = DataOperationValidator.Validate(operation, sourceMode: "test", sourceWritable: false);
        if (errors.Count > 0)
            return OperationResult.Refused(errors[0].Code);

        var source = await dataSources.FindAsync(applicationId, operation.DataSource, ct);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        if (!RestSourceSettings.TryParse(source.Settings, out var settings, out var settingsError))
            return OperationResult.InvalidResult(settingsError!);
        // The request target is fixed: scheme, host, port and basePath come from the Data
        // Source; each input fills exactly one path-segment placeholder. The check runs on
        // the formatted value for every input type: an empty value, a lone ., an inner ..
        // or /, \, ? or # can never change the path structure (#94 review — System.Uri
        // would turn \ into / for http/https).
        var pathTemplate = operation.Path ?? "";
        foreach (var name in DataOperationValidator.Placeholders(pathTemplate))
        {
            if (input is null || !input.TryGetValue(name, out var raw))
                return OperationResult.Refused("missing_input");
            var segment = OperationTemplates.Format(raw);
            if (segment.Length == 0 || segment == "." || segment.Contains("..")
                || segment.Contains('/') || segment.Contains('\\')
                || segment.Contains('?') || segment.Contains('#'))
                return OperationResult.Refused("invalid_input");
        }
        // Every placeholder value is percent-encoded, so %2F, spaces and ; stay inside one
        // segment; the query values are escaped when they are appended.
        if (!OperationTemplates.TryFill(pathTemplate, input, out var filledPath, out _,
                raw => Uri.EscapeDataString(OperationTemplates.Format(raw))))
            return OperationResult.Refused("missing_input");
        if (BuildUri(settings!, operation, filledPath) is not { } target)
            return OperationResult.InvalidResult("Data Operation path is invalid.");

        // The credential leaves only through one header, to the checked host; a CR or LF
        // inside a header name or value would split the request line.
        string? secret = null;
        if (source.SecretReference.Length > 0)
        {
            try
            {
                secret = await secrets.ResolveAsync(source.SecretReference, ct);
            }
            catch (SecretStoreUnavailableException)
            {
                return OperationResult.Refused("secret_store_unavailable");
            }
            if (settings!.AuthHeader.Contains('\r') || settings.AuthHeader.Contains('\n')
                || settings.AuthScheme.Contains('\r') || settings.AuthScheme.Contains('\n')
                || secret!.Contains('\r') || secret.Contains('\n'))
                return OperationResult.Refused("invalid_header");
        }

        var query = new StringBuilder();
        foreach (var (key, value) in operation.Query ?? new Dictionary<string, string>())
        {
            if (!OperationTemplates.TryFill(value, input, out var filled, out _))
                return OperationResult.Refused("missing_input");
            query.Append(query.Length == 0 ? '?' : '&')
                .Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(filled));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(operation.Method!), target);
            if (secret is not null)
            {
                var scheme = settings!.AuthScheme;
                var credential = scheme.Length == 0
                    ? secret
                    : $"{scheme} {secret}";
                request.Headers.Add(settings.AuthHeader, credential);
            }
            using var response = await egress.SendAsync(source, request, timeoutCts.Token);
            var statusCode = (int)response.StatusCode;
            if (statusCode is >= 300 and < 400)
                return OperationResult.Refused("redirect_refused");
            if (statusCode is < 200 or >= 300)
                return OperationResult.SourceError(
                    Scrub(await response.Content.ReadAsStringAsync(timeoutCts.Token), secret, statusCode));

            return await ReadOutputsAsync(response, operation, timeoutCts.Token);
        }
        catch (EgressRefusedException refused)
        {
            return OperationResult.Refused(refused.Reason);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return OperationResult.Timeout();
        }
        catch (HttpRequestException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
    }

    private Uri? BuildUri(RestSourceSettings settings, DataOperation operation, string path)
    {
        var host = settings.Host.Contains(':') && !settings.Host.StartsWith('[')
            ? $"[{settings.Host}]"
            : settings.Host;
        return Uri.TryCreate(
            $"{settings.Scheme}://{host}:{settings.Port}{settings.BasePath}{path}",
            UriKind.Absolute, out var uri)
            ? uri
            : null;
    }

    private static string Scrub(string body, string? secret, int statusCode)
    {
        var excerpt = body.Length > 200 ? body[..200] : body;
        if (!string.IsNullOrEmpty(secret))
            excerpt = excerpt.Replace(secret, "***", StringComparison.Ordinal);
        return $"HTTP {statusCode}: {excerpt}";
    }

    private static async Task<OperationResult> ReadOutputsAsync(HttpResponseMessage response,
        DataOperation operation, CancellationToken ct)
    {
        if (operation.Outputs is not { Count: > 0 })
            return OperationResult.Ok([]);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (JsonException)
        {
            return OperationResult.InvalidResult("The response body is not JSON.");
        }
        using (document)
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var output in operation.Outputs)
            {
                if (!TryPointer(document.RootElement, output.Column, out var value))
                    return OperationResult.InvalidResult(
                        $"""response pointer "{output.Column}" is missing.""");
                row[output.Name] = value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
                    JsonValueKind.Number => value.GetDecimal(),
                    _ => value.GetRawText(),
                };
            }
            return OperationResult.Ok([row]);
        }
    }

    /// <summary>Reads one RFC 6901 JSON pointer (<c>/data/total</c>, <c>~0</c>/<c>~1</c>
    /// escapes) from the response body (#94).</summary>
    private static bool TryPointer(JsonElement root, string pointer, out JsonElement value)
    {
        value = root;
        if (pointer.Length == 0 || pointer == "/")
            return pointer.Length == 0;
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            var token = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty(token, out value))
                continue;
            if (value.ValueKind == JsonValueKind.Array && int.TryParse(token, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var ordinal)
                && (uint)ordinal < (uint)value.GetArrayLength())
            {
                value = value[ordinal];
                continue;
            }
            return false;
        }
        return true;
    }
}
