using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EgxGenesis.Forms;
using EgxGenesis.Persistence;
using EgxGenesis.Plugins;
using Npgsql;

namespace EgxGenesis.Export;

/// <summary>The requested Application or Release does not exist (#224).</summary>
public sealed class ReleaseNotFoundException(Guid applicationId, int releaseNo)
    : Exception($"Release {releaseNo} was not found for Application {applicationId}.");

/// <summary>A Version pinned by the Release Manifest is missing (#224).</summary>
public sealed class ReleaseIncompleteException(string kind, string key, int version)
    : Exception($"The Release pins {kind}/{key}@{version}, which is missing.");

/// <summary>An active Release failed validation before export (#224).</summary>
public sealed class ReleaseInvalidException(IReadOnlyList<string> errors)
    : Exception(errors.FirstOrDefault() ?? "The active Release is invalid.")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// A Release exported as a credential-free Application Package (#224, ADR-0035): the manifest,
/// every pinned Definition Version and the Release's Workflow pins, with a deterministic
/// content hash. Reads only the registry, Releases and Definition Versions inside the
/// Application's scope; never Memberships, role grants, Data Sources or Business Records.
/// </summary>
public sealed class ApplicationPackage(string connectionString, FormComponentAdapter? components = null)
{
    private static readonly DateTimeOffset FixedTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Regex KeyPattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);
    private readonly IReadOnlySet<string> knownComponents =
        components?.KnownComponents() ?? FormComponentAdapter.BuiltInComponentTypes;

    public async Task<byte[]> ExportAsync(Guid applicationId, int releaseNo,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(connectionString, applicationId, null, PartnerScope.Internal,
            conn => ExportAsync(conn, applicationId, releaseNo, knownComponents, cancellationToken));

    private static async Task<byte[]> ExportAsync(NpgsqlConnection conn, Guid applicationId, int releaseNo,
        IReadOnlySet<string> knownComponents, CancellationToken cancellationToken)
    {
        string slug;
        string name;
        int? activeRelease;
        string manifestJson;
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT a.slug, a.name, a.active_release, r.manifest::text
            FROM applications.applications a
            JOIN applications.releases r ON r.application_id = a.id AND r.release_no = $2
            WHERE a.id = $1
            """, conn))
        {
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(releaseNo);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new ReleaseNotFoundException(applicationId, releaseNo);
            slug = reader.GetString(0);
            name = reader.GetString(1);
            activeRelease = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            manifestJson = reader.GetString(3);
        }

        var (pins, workflowPins) = ParseManifest(manifestJson);
        var definitions = new List<(string Kind, string Key, int Version, string Content)>(pins.Count);
        foreach (var pin in pins)
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT content::text
                FROM applications.definition_versions
                WHERE application_id = $1 AND kind = $2 AND key = $3 AND version = $4
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(pin.Kind);
            cmd.Parameters.AddWithValue(pin.Key);
            cmd.Parameters.AddWithValue(pin.Version);
            var content = await cmd.ExecuteScalarAsync(cancellationToken) as string;
            if (content is null)
                throw new ReleaseIncompleteException(pin.Kind, pin.Key, pin.Version);
            definitions.Add((pin.Kind, pin.Key, pin.Version, content));
        }

        // #224: the active Release is what a target environment would publish, so re-run the
        // Form schema validator before handing out its package. #238: a published Release's
        // known component plugins stay valid for export even after the plugin is disabled;
        // an unknown component type is still refused.
        if (activeRelease == releaseNo)
        {
            var errors = new List<string>();
            foreach (var definition in definitions.Where(definition => definition.Kind == "Form"))
                errors.AddRange(FormioSchema.UnsupportedFeatures(definition.Content,
                    enabledPluginTypes: knownComponents, knownPluginTypes: knownComponents));
            if (errors.Count > 0)
                throw new ReleaseInvalidException(errors);
        }

        var manifest = new PackageManifest(
            1,
            new PackageApplication(slug, name),
            releaseNo,
            definitions.Select(definition => new PackageDefinition(definition.Kind, definition.Key,
                definition.Version)).ToArray(),
            workflowPins.Select(workflow => new PackageWorkflow(workflow.Key, workflow.VersionId)).ToArray(),
            [],
            "");
        var unsignedManifest = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var definitionFiles = definitions
            .OrderBy(definition => DefinitionPath(definition.Kind, definition.Key), StringComparer.Ordinal)
            .Select(definition => (
                Path: DefinitionPath(definition.Kind, definition.Key),
                Bytes: Encoding.UTF8.GetBytes(definition.Content)))
            .ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(unsignedManifest);
        foreach (var file in definitionFiles)
            hash.AppendData(file.Bytes);
        var contentSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest with { ContentSha256 = contentSha256 });

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entries = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["manifest.json"] = manifestBytes,
            };
            foreach (var file in definitionFiles)
                entries[file.Path] = file.Bytes;
            foreach (var (path, bytes) in entries)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = FixedTimestamp;
                await using var entryStream = entry.Open();
                await entryStream.WriteAsync(bytes, cancellationToken);
            }
        }
        return stream.ToArray();
    }

    private static (IReadOnlyList<(string Kind, string Key, int Version)> Definitions,
        IReadOnlyList<(string Key, string VersionId)> Workflows) ParseManifest(string manifestJson)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(manifestJson);
        }
        catch (JsonException exception)
        {
            throw new ReleaseInvalidException([exception.Message]);
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schemaVersion", out var schemaVersion)
                || schemaVersion.ValueKind != JsonValueKind.Number || schemaVersion.GetInt32() != 2)
                throw new ReleaseInvalidException(["Manifest is not schemaVersion 2."]);

            var definitions = new List<(string Kind, string Key, int Version)>();
            if (root.TryGetProperty("definitions", out var definitionArray))
            {
                if (definitionArray.ValueKind != JsonValueKind.Array)
                    throw new ReleaseInvalidException(["Manifest definitions must be an array."]);
                foreach (var item in definitionArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("kind", out var kindElement)
                        || kindElement.ValueKind != JsonValueKind.String
                        || !item.TryGetProperty("key", out var keyElement)
                        || keyElement.ValueKind != JsonValueKind.String
                        || !item.TryGetProperty("version", out var versionElement)
                        || versionElement.ValueKind != JsonValueKind.Number
                        || !versionElement.TryGetInt32(out var version) || version < 1)
                        throw new ReleaseInvalidException(["Manifest contains an invalid definition pin."]);
                    var kind = kindElement.GetString()!;
                    var key = keyElement.GetString()!;
                    if (!KeyPattern.IsMatch(kind) || !KeyPattern.IsMatch(key))
                        throw new ReleaseInvalidException(["Manifest contains an invalid definition pin."]);
                    definitions.Add((kind, key, version));
                }
            }

            var workflows = new List<(string Key, string VersionId)>();
            if (root.TryGetProperty("workflows", out var workflowArray))
            {
                if (workflowArray.ValueKind != JsonValueKind.Array)
                    throw new ReleaseInvalidException(["Manifest workflows must be an array."]);
                foreach (var item in workflowArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !item.TryGetProperty("definitionId", out var keyElement)
                        || keyElement.ValueKind != JsonValueKind.String
                        || !item.TryGetProperty("versionId", out var versionElement)
                        || versionElement.ValueKind != JsonValueKind.String)
                        throw new ReleaseInvalidException(["Manifest contains an invalid workflow pin."]);
                    workflows.Add((keyElement.GetString()!, versionElement.GetString()!));
                }
            }

            return (definitions, workflows);
        }
    }

    private static string DefinitionPath(string kind, string key) => $"definitions/{kind}/{key}.json";

    private sealed record PackageManifest(
        [property: JsonPropertyName("packageVersion"), JsonPropertyOrder(0)] int PackageVersion,
        [property: JsonPropertyName("application"), JsonPropertyOrder(1)] PackageApplication Application,
        [property: JsonPropertyName("releaseNo"), JsonPropertyOrder(2)] int ReleaseNo,
        [property: JsonPropertyName("definitions"), JsonPropertyOrder(3)]
        IReadOnlyList<PackageDefinition> Definitions,
        [property: JsonPropertyName("workflows"), JsonPropertyOrder(4)]
        IReadOnlyList<PackageWorkflow> Workflows,
        [property: JsonPropertyName("plugins"), JsonPropertyOrder(5)] IReadOnlyList<object> Plugins,
        [property: JsonPropertyName("contentSha256"), JsonPropertyOrder(6)] string ContentSha256);

    private sealed record PackageApplication(
        [property: JsonPropertyName("key"), JsonPropertyOrder(0)] string Key,
        [property: JsonPropertyName("name"), JsonPropertyOrder(1)] string Name);

    private sealed record PackageDefinition(
        [property: JsonPropertyName("kind"), JsonPropertyOrder(0)] string Kind,
        [property: JsonPropertyName("key"), JsonPropertyOrder(1)] string Key,
        [property: JsonPropertyName("version"), JsonPropertyOrder(2)] int Version);

    private sealed record PackageWorkflow(
        [property: JsonPropertyName("key"), JsonPropertyOrder(0)] string Key,
        [property: JsonPropertyName("versionId"), JsonPropertyOrder(1)] string VersionId);
}
