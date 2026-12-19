using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.Export;

/// <summary>Saves a package's Workflow Definition Versions in the Application's Elsa tenant (#225).</summary>
public interface IWorkflowImportClient
{
    /// <summary>Platform:WorkerUrl and the platform-internal client secret are both set (#89).</summary>
    bool IsConfigured { get; }

    Task<IReadOnlyList<WorkflowReleasePin>> ImportAsync(Guid applicationId,
        IReadOnlyList<PackageWorkflow> workflows, CancellationToken cancellationToken = default);
}

public sealed record PackageWorkflow(string Key, int Version, string Content);

public sealed record PackageImportResult(int ReleaseNo, bool Active, string PackageHash,
    IReadOnlyList<WorkflowReleasePin> WorkflowPins, bool Idempotent = false);

/// <summary>The upload is not an Application Package (#225).</summary>
public sealed class InvalidPackageException() : Exception("The package is not an Application Package.");

/// <summary>A Data Source reference in the package names no target Data Source (#225).</summary>
public sealed class UnmappedDataSourceException(string reference)
    : Exception($"No target Data Source is mapped for \"{reference}\".");

/// <summary>The mapped Data Source does not belong to the target Application (#225).</summary>
public sealed class DataSourceNotFoundException(string key)
    : Exception($"Data Source \"{key}\" does not exist in this Application.");

/// <summary>A package with Workflows cannot be published without the worker (#225).</summary>
public sealed class PublisherNotConfiguredException()
    : Exception("The workflow publisher is not configured.");

/// <summary>
/// Imports an Application Package (#225, ADR-0035): the package is read in memory, its tenant
/// properties are dropped, its Data Source references are mapped to the target Application, and
/// its Release and Definition Versions are written at their own numbers. Import never activates;
/// Publish on import runs the full validation path against the target's own model.
/// </summary>
public sealed class ApplicationPackageImport(IApplications applications, IWorkflowImportClient workflows,
    IDataSources dataSourceRegistry)
{
    private const int MaxEntries = 1000;
    private const long MaxUncompressedBytes = 100L * 1024 * 1024;
    private static readonly Regex KeyPattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);

    public async Task<PackageImportResult> ImportAsync(Guid applicationId, Guid actorId, Stream package,
        IReadOnlyDictionary<string, string> dataSources, bool publish,
        CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await package.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        var packageHash = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var (releaseNo, packaged) = ReadPackage(bytes);
        var definitions = new List<PackageDefinition>(packaged.Count);
        foreach (var (pin, content) in packaged)
            definitions.Add(new PackageDefinition(pin,
                await RewriteAsync(applicationId, content, dataSources, cancellationToken)));

        // Nothing is written, and no worker is called, when the number is already taken (#225).
        var existing = await applications.GetReleasePackageHashAsync(applicationId, releaseNo, cancellationToken);
        if (existing is not null)
        {
            if (existing != packageHash)
                throw new ReleaseConflictException(releaseNo);
            return await ExistingAsync(applicationId, actorId, releaseNo, packageHash, publish, cancellationToken);
        }

        var packagedWorkflows = definitions
            .Where(definition => definition.Pin.Kind == DefinitionKind.Workflow)
            .Select(definition => new PackageWorkflow(definition.Pin.Key, definition.Pin.Version, definition.Content))
            .ToArray();
        if (publish && packagedWorkflows.Length > 0 && !workflows.IsConfigured)
            throw new PublisherNotConfiguredException();

        IReadOnlyList<WorkflowReleasePin> pins = packagedWorkflows.Length == 0
            ? []
            : await workflows.ImportAsync(applicationId, packagedWorkflows, cancellationToken);
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            definitions = definitions.Select(definition => new
            {
                kind = definition.Pin.Kind.ToString(),
                key = definition.Pin.Key,
                version = definition.Pin.Version,
            }).ToArray(),
            workflows = pins,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var imported = await applications.ImportReleaseAsync(applicationId, actorId, releaseNo, manifest,
            definitions, dataSources, pins, packageHash, cancellationToken);
        return publish
            ? new PackageImportResult(
                await applications.PublishImportedAsync(applicationId, actorId, imported, cancellationToken),
                true, packageHash, pins)
            : new PackageImportResult(imported, false, packageHash, pins);
    }

    // The same package again: the stored pins answer, and a Publish that failed validation before
    // still activates the imported Release.
    private async Task<PackageImportResult> ExistingAsync(Guid applicationId, Guid actorId, int releaseNo,
        string packageHash, bool publish, CancellationToken cancellationToken)
    {
        var pins = await applications.GetReleaseWorkflowsAsync(applicationId, releaseNo, cancellationToken);
        var active = await applications.GetActiveReleaseNoAsync(applicationId, cancellationToken) == releaseNo;
        if (publish && !active)
            await applications.PublishImportedAsync(applicationId, actorId, releaseNo, cancellationToken);
        return new PackageImportResult(releaseNo, publish || active, packageHash, pins, Idempotent: true);
    }

    private static (int ReleaseNo, IReadOnlyList<(DefinitionPin Pin, string Content)> Definitions) ReadPackage(
        byte[] bytes)
    {
        using var archive = OpenArchive(bytes);
        var names = new HashSet<string>(StringComparer.Ordinal);
        long declared = 0;
        foreach (var entry in archive.Entries)
        {
            // Zip slip and every other name outside the package shape are refused before a read.
            if (!IsPackageEntry(entry.FullName) || !names.Add(entry.FullName))
                throw new InvalidPackageException();
            declared += entry.Length;
        }
        if (names.Count > MaxEntries || declared > MaxUncompressedBytes)
            throw new InvalidPackageException();

        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long actual = 0;
        foreach (var entry in archive.Entries)
        {
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                // A header that understates its Length cannot get past this either.
                if ((actual += read) > MaxUncompressedBytes)
                    throw new InvalidPackageException();
                memory.Write(chunk, 0, read);
            }
            contents[entry.FullName] = memory.ToArray();
        }

        if (!contents.TryGetValue("manifest.json", out var manifestBytes))
            throw new InvalidPackageException();
        JsonDocument manifest;
        try
        {
            manifest = JsonDocument.Parse(manifestBytes);
        }
        catch (JsonException)
        {
            throw new InvalidPackageException();
        }

        using (manifest)
        {
            var root = manifest.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("releaseNo", out var releaseElement)
                || releaseElement.ValueKind != JsonValueKind.Number
                || !releaseElement.TryGetInt32(out var releaseNo) || releaseNo < 1
                || !root.TryGetProperty("definitions", out var pins)
                || pins.ValueKind != JsonValueKind.Array)
                throw new InvalidPackageException();

            var definitions = new List<(DefinitionPin, string)>();
            var pinned = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in pins.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("kind", out var kindElement)
                    || kindElement.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("key", out var keyElement)
                    || keyElement.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("version", out var versionElement)
                    || versionElement.ValueKind != JsonValueKind.Number
                    || !versionElement.TryGetInt32(out var version) || version < 1
                    || !DefinitionKinds.TryParse(kindElement.GetString(), out var kind)
                    || !KeyPattern.IsMatch(keyElement.GetString()!))
                    throw new InvalidPackageException();
                var path = $"definitions/{kind}/{keyElement.GetString()}.json";
                if (!pinned.Add(path) || !contents.TryGetValue(path, out var content))
                    throw new InvalidPackageException();
                definitions.Add((new DefinitionPin(kind, keyElement.GetString()!, version),
                    Encoding.UTF8.GetString(content)));
            }
            // Every entry but manifest.json belongs to a pin: nothing unpinned is imported.
            if (pinned.Count != contents.Count - 1)
                throw new InvalidPackageException();
            return (releaseNo, definitions);
        }
    }

    // An upload that is not a zip at all is refused like a hostile name, never a 500.
    private static ZipArchive OpenArchive(byte[] bytes)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        }
        catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
        {
            throw new InvalidPackageException();
        }
    }

    private static bool IsPackageEntry(string name)
    {
        if (name.Length == 0 || name.Contains('\\') || Path.IsPathRooted(name))
            return false;
        var segments = name.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
            return false;
        if (name == "manifest.json")
            return true;
        return segments.Length == 3 && segments[0] == "definitions"
            && segments[2].EndsWith(".json", StringComparison.Ordinal)
            && DefinitionKinds.TryParse(segments[1], out _)
            && KeyPattern.IsMatch(segments[2][..^".json".Length]);
    }

    private async Task<string> RewriteAsync(Guid applicationId, string content,
        IReadOnlyDictionary<string, string> dataSources, CancellationToken cancellationToken)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            throw new InvalidPackageException();
        }
        if (node is null)
            throw new InvalidPackageException();

        var references = new List<(JsonObject Parent, string Name, string Reference, bool IsId)>();
        Collect(node, references);
        foreach (var (parent, name, reference, isId) in references)
        {
            if (!dataSources.TryGetValue(reference, out var key))
                throw new UnmappedDataSourceException(reference);
            var source = await dataSourceRegistry.FindAsync(applicationId, key, cancellationToken);
            if (source is null || source.ApplicationId != applicationId)
                throw new DataSourceNotFoundException(key);
            parent[name] = isId ? JsonValue.Create(source.Id.ToString()) : JsonValue.Create(source.Key);
        }
        return node.ToJsonString();
    }

    // Every tenantId and applicationId the package carries is dropped; only Data Source
    // references are rewritten (#225). Unrelated uuids — record and entry-point ids — are kept.
    private static void Collect(JsonNode node,
        List<(JsonObject Parent, string Name, string Reference, bool IsId)> references)
    {
        switch (node)
        {
            case JsonObject json:
                foreach (var property in json.ToArray())
                {
                    if (property.Key is "tenantId" or "applicationId")
                    {
                        json.Remove(property.Key);
                        continue;
                    }
                    if (property.Key is "dataSourceId" or "dataSource")
                    {
                        if (property.Value is not JsonValue value
                            || !value.TryGetValue<string>(out var reference))
                            throw new UnmappedDataSourceException(property.Key);
                        references.Add((json, property.Key, reference, property.Key == "dataSourceId"));
                        continue;
                    }
                    if (property.Value is not null)
                        Collect(property.Value, references);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    if (item is not null)
                        Collect(item, references);
                break;
        }
    }
}
