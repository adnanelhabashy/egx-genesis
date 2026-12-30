using System.Reflection;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>#468: the <c>plugin</c> Data Operation kind. The Data Source names the connector plugin;
/// Publish and the real <see cref="IIntegrations.RunAsync"/> check it, and the platform owns the
/// credential reference, the timeout and the row cap.</summary>
public sealed class ConnectorPluginRunTests
{
    private static readonly Guid App = Guid.NewGuid();
    private const string OwnReference = "bao://secret/data/applications/own/crm";
    private const string OtherReference = "bao://secret/data/applications/other/erp";

    private static string Definition(string extra = "", string inputs = "[]", string outputs = "[]",
        string kind = "plugin", int timeoutSeconds = 30, int maxRows = 100, bool readOnly = true) =>
        $$"""
        {"dataSource":"crm","kind":"{{kind}}","inputs":{{inputs}},"outputs":{{outputs}},{{extra}}
         "readOnly":{{(readOnly ? "true" : "false")}},"timeoutSeconds":{{timeoutSeconds}},"maxRows":{{maxRows}}}
        """;

    // ---------------------------------------------------------------- Publish seam

    [Theory]
    [InlineData("\"idempotent\":true,", null)]
    [InlineData("\"sql\":\"select 1\",", "unknown_setting")]
    [InlineData("\"method\":\"GET\",", "unknown_setting")]
    [InlineData("\"path\":\"/x\",", "unknown_setting")]
    [InlineData("\"query\":{},", "unknown_setting")]
    [InlineData("\"to\":\"a@egx.test\",", "unknown_setting")]
    [InlineData("\"pluginId\":\"probe\",", "unknown_setting")]
    public async Task Plugin_definition_takes_only_its_own_settings(string extra, string? expected)
    {
        var errors = await ValidateAsync(Definition(extra), new Setup(typeof(RecordingPlugin)));
        if (expected is null) Assert.Empty(errors);
        else Assert.StartsWith(expected, Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shared_rules_apply_to_a_plugin_operation()
    {
        var setup = new Setup(typeof(RecordingPlugin));
        Assert.StartsWith("timeout_too_large", Assert.Single(await ValidateAsync(Definition(timeoutSeconds: 61), setup)));
        Assert.StartsWith("rows_too_large", Assert.Single(await ValidateAsync(Definition(maxRows: 5001), setup)));
        Assert.StartsWith("write_on_select_only", Assert.Single(await ValidateAsync(Definition(readOnly: false), setup)));
        Assert.StartsWith("read_only_mismatch",
            Assert.Single(await ValidateAsync(Definition(), setup with { Mode = "read_write" })));
        Assert.StartsWith("output_column_missing",
            Assert.Single(await ValidateAsync(Definition(outputs: """[{"name":"id","type":"string"}]"""), setup)));
    }

    [Theory]
    [InlineData("credentialRef")]
    [InlineData("CREDENTIALREF")]
    public async Task Definition_declaring_credentialRef_is_refused(string name)
    {
        var setup = new Setup(typeof(RecordingPlugin));
        var definition = Definition(inputs: $$"""[{"name":"{{name}}","type":"string"}]""");

        Assert.StartsWith("reserved_input", Assert.Single(await ValidateAsync(definition, setup)));

        var result = await RunAsync(definition, setup, new() { [name] = OtherReference });
        Assert.Equal((OperationOutcome.Refused, "reserved_input"), (result.Outcome, result.ErrorCode));
        Assert.Equal(0, setup.Secrets.ResolveCalls);
    }

    // sourceKind, enabled, operation kind, expected code at Publish and at run time.
    [Theory]
    [InlineData("probe", true, "plugin", null)]
    [InlineData("probe", false, "plugin", "connector_kind_disabled")]
    [InlineData("missing", true, "plugin", "connector_kind_disabled")]
    [InlineData("rest", true, "plugin", "source_kind_mismatch")]
    [InlineData("probe", true, "rest", "source_kind_mismatch")]
    [InlineData("probe", false, "rest", "source_kind_mismatch")]
    [InlineData("probe", true, "sql", "source_kind_mismatch")]
    public async Task Source_and_operation_kinds_must_fit(string sourceKind, bool enabled, string kind, string? expected)
    {
        var setup = new Setup(typeof(RecordingPlugin)) { SourceKind = sourceKind, Enabled = enabled };
        var definition = kind switch
        {
            "rest" => """{"dataSource":"crm","kind":"rest","method":"GET","path":"/x","inputs":[],"outputs":[],"timeoutSeconds":30,"maxRows":100}""",
            "sql" => Definition("\"sql\":\"select 1\",", kind: "sql"),
            _ => Definition(),
        };

        var errors = await ValidateAsync(definition, setup);
        var result = await RunAsync(definition, setup);

        if (expected is null)
        {
            Assert.Empty(errors);
            Assert.Equal(OperationOutcome.Ok, result.Outcome);
            return;
        }
        Assert.StartsWith(expected + ": ", Assert.Single(errors), StringComparison.Ordinal);
        Assert.Equal((OperationOutcome.Refused, expected), (result.Outcome, result.ErrorCode));
        Assert.Equal(0, setup.Secrets.ResolveCalls);
    }

    // A plugin whose key is a built-in kind never takes that kind over, and is never offered.
    [Fact]
    public async Task Plugin_key_equal_to_a_built_in_kind_is_ignored()
    {
        var setup = new Setup(typeof(RecordingPlugin)) { PluginKey = "rest", SourceKind = "rest" };
        await using var provider = Provider(Definition(), setup);

        Assert.Empty(await provider.GetRequiredService<IConnectorPlugins>().ListAsync(App, Guid.NewGuid()));
        var result = await RunAsync(Definition(), setup);
        Assert.Equal("source_kind_mismatch", result.ErrorCode);
    }

    // ---------------------------------------------------------------- run time

    [Fact]
    public async Task Caller_credentialRef_never_reaches_the_plugin()
    {
        var setup = new Setup(typeof(RecordingPlugin));
        var definition = Definition(inputs: """[{"name":"customer","type":"integer"}]""");

        var result = await RunAsync(definition, setup, new()
        {
            ["customer"] = "42", ["credentialRef"] = OtherReference, ["CredentialRef"] = OtherReference,
        });

        Assert.Equal(OperationOutcome.Ok, result.Outcome);
        // Only declared inputs, converted to their declared type, and the source's own reference.
        Assert.Equal(new Dictionary<string, object?> { ["customer"] = 42L, ["credentialRef"] = OwnReference },
            RecordingPlugin.Input);
        Assert.Equal([OwnReference], setup.Secrets.References);
    }

    [Fact]
    public async Task Inputs_are_typed_and_required()
    {
        var setup = new Setup(typeof(RecordingPlugin));
        var definition = Definition(inputs: """[{"name":"customer","type":"integer"}]""");

        Assert.Equal("missing_input", (await RunAsync(definition, setup)).ErrorCode);
        Assert.Equal("invalid_input", (await RunAsync(definition, setup, new() { ["customer"] = "x" })).ErrorCode);
        Assert.Equal(0, setup.Secrets.ResolveCalls);
    }

    [Fact]
    public async Task Scoped_store_refuses_another_reference_and_every_write()
    {
        var setup = new Setup(typeof(ReachingPlugin));

        var result = await RunAsync(Definition(), setup);

        Assert.Equal(OperationOutcome.Ok, result.Outcome);
        Assert.Equal(["refused", "refused"], ReachingPlugin.Attempts);
        Assert.Empty(setup.Secrets.References);
        Assert.Equal(0, setup.Secrets.Writes);
    }

    [Fact]
    public async Task Plugin_that_ignores_cancellation_times_out()
    {
        try
        {
            var result = await RunAsync(Definition(timeoutSeconds: 1), new Setup(typeof(BlockingPlugin)))
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OperationOutcome.Timeout, result.Outcome);
        }
        finally
        {
            BlockingPlugin.Release.Set();
        }
    }

    [Fact]
    public async Task Rows_are_capped_and_mapped_to_the_declared_outputs()
    {
        var setup = new Setup(typeof(RowsPlugin));
        var result = await RunAsync(
            Definition(outputs: """[{"name":"id","type":"integer","column":"n"}]""", maxRows: 3), setup);
        Assert.Equal([1, 2, 3], result.Rows.Select(row => row["id"]));
        Assert.All(result.Rows, row => Assert.Single(row));

        var missing = await RunAsync(
            Definition(outputs: """[{"name":"id","type":"integer","column":"absent"}]"""), setup);
        Assert.Equal(OperationOutcome.InvalidResult, missing.Outcome);
    }

    // A failing plugin is a source error like any other: one attempt for a write that is not
    // idempotent, one Incident, and no exception text, which may hold the credential.
    [Fact]
    public async Task Failing_plugin_opens_an_incident_without_its_message()
    {
        var setup = new Setup(typeof(ThrowingPlugin)) { Mode = "read_write" };
        var result = await RunAsync(Definition(readOnly: false), setup,
            incident: new OperationIncidentContext(App, "op", Guid.NewGuid(), "activity"));

        Assert.Equal(OperationOutcome.SourceError, result.Outcome);
        Assert.DoesNotContain("own-secret", result.Message);
        Assert.True(result.IncidentOpened);
        var incident = Assert.Single(setup.Incidents.Opened);
        Assert.Equal((1, "source_error"), (incident.Attempt, incident.ErrorCode));
    }

    [Fact]
    public async Task Secret_store_outage_is_refused()
    {
        var setup = new Setup(typeof(RecordingPlugin));
        setup.Secrets.Available = false;
        Assert.Equal("secret_store_unavailable", (await RunAsync(Definition(), setup)).ErrorCode);
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Setup(Type Plugin)
    {
        public string PluginKey { get; init; } = "probe";
        public string SourceKind { get; init; } = "probe";
        public string Mode { get; init; } = "read_only";
        public bool Enabled { get; init; } = true;
        public OwnSecretStore Secrets { get; } = new();
        public RecordingIncidents Incidents { get; } = new();
    }

    private static async Task<IReadOnlyList<string>> ValidateAsync(string definition, Setup setup)
    {
        await using var provider = Provider(definition, setup);
        return await provider.GetRequiredService<IDataOperationValidator>().ValidateAsync(App, definition);
    }

    private static async Task<OperationResult> RunAsync(string definition, Setup setup,
        Dictionary<string, object?>? input = null, OperationIncidentContext? incident = null)
    {
        await using var provider = Provider(definition, setup);
        return await provider.GetRequiredService<IIntegrations>().RunAsync(App, "op", input ?? [],
            Guid.NewGuid(), [], CancellationToken.None, incident: incident);
    }

    private static ServiceProvider Provider(string definition, Setup setup)
    {
        var manifest = new PluginManifest("probe-plugin", "1.0.0", "MIT", "1.0.0",
            [new PluginContribution("connector", setup.Plugin.FullName!)])
        {
            Kind = PluginKind.Connector,
            Key = setup.PluginKey,
        };
        // The registry is filled only by Discover; a test plugin has no directory of its own.
        var registry = (PluginRegistry)typeof(PluginRegistry)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, [typeof(IReadOnlyList<LoadedPlugin>)])!
            .Invoke([new[] { new LoadedPlugin(manifest, setup.Plugin.Assembly) }]);
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton<IPluginRegistry>(new Enablement(setup.Enabled));
        services.AddIntegrationsModule(_ => "Host=127.0.0.1;Database=unused", _ => setup.Secrets);
        services.AddSingleton<IApplications>(new FakeApplications(definition));
        services.AddSingleton<IIncidents>(setup.Incidents);
        services.AddSingleton<IDataSources>(new FakeDataSources(new DataSource(Guid.NewGuid(), App, "crm", "CRM",
            setup.SourceKind, setup.Mode, false, OwnReference, [], "{}")));
        return services.BuildServiceProvider();
    }

    private sealed class Enablement(bool enabled) : IPluginRegistry
    {
        public IReadOnlySet<string> Known(PluginKind kind) => new HashSet<string> { "probe-plugin" };

        public Task<IReadOnlySet<string>> EnabledAsync(Guid applicationId, PluginKind kind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(enabled ? new HashSet<string> { "probe-plugin" } : []);
    }

    private sealed class OwnSecretStore : ISecretStore
    {
        public bool Available { get; set; } = true;
        public List<string> References { get; } = [];
        public int ResolveCalls => References.Count;
        public int Writes { get; private set; }

        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        {
            References.Add(reference);
            return Available ? Task.FromResult("own-secret") : throw new SecretStoreUnavailableException(reference);
        }

        public Task<string> WriteAsync(Guid applicationId, string key, string secret,
            CancellationToken cancellationToken = default)
        {
            Writes++;
            return Task.FromResult(OwnReference);
        }
    }

    private sealed class RecordingIncidents : IIncidents
    {
        public List<IncidentSource> Opened { get; } = [];

        public Task<Guid> OpenAsync(Guid applicationId, IncidentSource source,
            CancellationToken cancellationToken = default)
        {
            Opened.Add(source);
            return Task.FromResult(Guid.NewGuid());
        }

        public Task<IReadOnlyList<Incident>> ListAsync(Guid applicationId, int take, Guid? after,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Incident> ActAsync(Guid applicationId, Guid incidentId, IncidentAction action, string reason,
            Guid actorId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class RecordingPlugin(ISecretStore secrets) : IDataSourceConnector
    {
        public static IReadOnlyDictionary<string, object?>? Input { get; private set; }

        public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
            IReadOnlyDictionary<string, object?> input, CancellationToken ct)
        {
            Input = input;
            await secrets.ResolveAsync((string)input["credentialRef"]!, ct);
            return OperationResult.Ok([]);
        }
    }

    internal sealed class ReachingPlugin(ISecretStore secrets) : IDataSourceConnector
    {
        public static List<string> Attempts { get; } = [];

        public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
            IReadOnlyDictionary<string, object?> input, CancellationToken ct)
        {
            Attempts.Clear();
            foreach (var attempt in new Func<Task<string>>[]
                     {
                         () => secrets.ResolveAsync(OtherReference, ct),
                         () => secrets.WriteAsync(applicationId, "crm", "stolen", ct),
                     })
            {
                try
                {
                    await attempt();
                    Attempts.Add("allowed");
                }
                catch (InvalidOperationException)
                {
                    Attempts.Add("refused");
                }
            }
            return OperationResult.Ok([]);
        }
    }

    internal sealed class BlockingPlugin(ISecretStore secrets) : IDataSourceConnector
    {
        public static ManualResetEventSlim Release { get; } = new();

        // Blocks its thread before the first await, the worst case for a cooperative timeout.
        public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
            IReadOnlyDictionary<string, object?> input, CancellationToken ct)
        {
            _ = secrets;
            Release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            return Task.FromResult(OperationResult.Ok([]));
        }
    }

    internal sealed class RowsPlugin(ISecretStore secrets) : IDataSourceConnector
    {
        public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
            IReadOnlyDictionary<string, object?> input, CancellationToken ct)
        {
            _ = secrets;
            return Task.FromResult(OperationResult.Ok(Enumerable.Range(1, 50)
                .Select(n => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["n"] = n, ["undeclared"] = "x",
                })
                .ToArray()));
        }
    }

    internal sealed class ThrowingPlugin(ISecretStore secrets) : IDataSourceConnector
    {
        public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
            IReadOnlyDictionary<string, object?> input, CancellationToken ct) =>
            throw new HttpRequestException(
                "failed with " + await secrets.ResolveAsync((string)input["credentialRef"]!, ct));
    }
}
