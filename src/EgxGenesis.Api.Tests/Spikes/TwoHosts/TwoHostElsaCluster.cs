using System.Data.Common;
using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Scheduling;
using Elsa.Scheduling.Activities;
using Elsa.Scheduling.Quartz.Features;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Distributed.Extensions;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Results;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using VersionOptions = Elsa.Common.Models.VersionOptions;

namespace EgxGenesis.Api.Tests.Spikes.TwoHosts;

/// <summary>
/// Phase 0 P3 spike: two identical Elsa hosts against one PostgreSQL database, as ADR-0044
/// describes production. Each host runs the workflow runtime with the distributed features
/// Elsa requires on multiple nodes: PostgreSQL advisory locking (Medallion), a clustered
/// Quartz job store for timers, and the per-host definition cache whose invalidation the
/// Release refresh Endpoint will call (ADR-0045).
/// </summary>
public sealed class TwoHostElsaCluster : IAsyncLifetime
{
    private readonly string databaseName = $"egx_p3_{Guid.NewGuid():N}";
    private string connection = null!;
    private bool databaseCreated;

    private ClusterHost? hostA;
    private ClusterHost? hostB;

    public ClusterHost HostA => hostA ?? throw new InvalidOperationException("host A is not running");
    public ClusterHost HostB => hostB ?? throw new InvalidOperationException("host B is not running");

    public async Task InitializeAsync()
    {
        connection = new NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString) { Database = databaseName }.ConnectionString;
        await using (var database = await OpenAsync(PostgresTestSettings.AdminConnectionString))
        {
            await using var create = new NpgsqlCommand($"create database {databaseName}", database);
            await create.ExecuteNonQueryAsync();
            databaseCreated = true;
        }

        await ExecuteAsync("""
            create table p3_step_log (
                id bigserial primary key,
                instance_id text not null,
                step text not null,
                host text not null,
                at timestamptz not null default now()
            );
            """);

        await StartHostsAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            await StopHostAsync(hostA);
            await StopHostAsync(hostB);
        }
        finally
        {
            if (databaseCreated)
            {
                await using var database = await OpenAsync(PostgresTestSettings.AdminConnectionString);
                await using var drop = new NpgsqlCommand($"drop database {databaseName} with (force)", database);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    /// <summary>Hosts start one at a time, as the rolling deployments of ADR-0044 do.</summary>
    public async Task StartHostsAsync()
    {
        await StopHostAsync(hostB);
        await StopHostAsync(hostA);
        hostA = null;
        hostB = null;
        hostA = await StartHostAsync("host-a");
        hostB = await StartHostAsync("host-b");
    }

    public Task EnsureHostsRunningAsync() => AreHostsRunning() ? Task.CompletedTask : StartHostsAsync();

    private bool AreHostsRunning() => hostA is { IsStopped: false } && hostB is { IsStopped: false };

    public async Task StopHostAAsync()
    {
        await StopHostAsync(hostA);
        hostA = null;
    }

    private static async Task StopHostAsync(ClusterHost? host)
    {
        if (host != null)
            await host.DisposeAsync();
    }

    public async Task RestartHostsAsync()
    {
        // A graceful Stop is what restart: always gives the containers (ADR-0044);
        // Dispose removes the process. Both hosts are down at the same time.
        var a = hostA;
        var b = hostB;
        hostA = null;
        hostB = null;
        if (b != null)
            await b.DisposeAsync();
        if (a != null)
            await a.DisposeAsync();
        await StartHostsAsync();
    }

    private async Task<ClusterHost> StartHostAsync(string name)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(new StepRecorder(name, connection));
        builder.Services.AddElsa(elsa =>
        {
            elsa
                .UseWorkflowManagement(management =>
                {
                    management.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
                    management.UseCache(); // the per-host definition cache the refresh Endpoint must clear (ADR-0045)
                })
                .UseWorkflowRuntime(runtime =>
                {
                    runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
                    runtime.UseDistributedRuntime(); // locks every run/resume/delete and deduplicates the bookmark queue
                    runtime.DistributedLockProvider = _ => new PostgresDistributedSynchronizationProvider(connection); // PostgreSQL advisory locks
                    runtime.DistributedLockingOptions = options => options.LockAcquisitionTimeout = TimeSpan.FromSeconds(30);
                })
                .UseScheduling(scheduling => scheduling.UseQuartzScheduler()) // timers go through Quartz, not the in-memory scheduler
                .AddWorkflow<P3WaitingWorkflow>()
                .AddWorkflow<P3DelayWorkflow>()
                .AddActivity<WaitForP3Event>()
                .AddActivity<RecordStep>();
            elsa.UseQuartz(quartz => quartz.UsePostgreSql(connection, useClustering: true));
        });

        var host = builder.Build();
        QuartzLogRouter.PointTo(host.Services.GetRequiredService<ILoggerFactory>());
        await host.StartAsync();
        return new ClusterHost(name, host);
    }

    public async Task<string> StartWorkflowOnAsync(ClusterHost host, string workflowName)
    {
        var scope = host.Services.CreateAsyncScope();
        await using (scope)
        {
            var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
            var client = await runtime.CreateClientAsync();
            var result = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(workflowName, VersionOptions.Published),
            });
            return result.WorkflowInstanceId;
        }
    }

    /// <summary>The external stimulus, delivered to a host the way the platform Runtime would deliver it.</summary>
    public static async Task<SendStimulusResult> SendStimulusAsync(ClusterHost host, string instanceId, string eventName)
    {
        var scope = host.Services.CreateAsyncScope();
        await using (scope)
        {
            var sender = scope.ServiceProvider.GetRequiredService<IStimulusSender>();
            return await sender.SendAsync(
                typeof(WaitForP3Event).FullName!, // Elsa 3.7.1 keys bookmarks by the full activity type name
                eventName,
                new StimulusMetadata { WorkflowInstanceId = instanceId });
        }
    }

    public Task<int> CountStepsAsync(string instanceId, string step)
    {
        var row = QueryAsync($"select count(*)::int from p3_step_log where instance_id = @instance and step = @step",
            r => r.GetInt32(0), ("instance", instanceId), ("step", step));
        return SingleAsync(row);
    }

    public Task<List<(string Step, string Host)>> StepsAsync(string instanceId) =>
        QueryAsync($"select step, host from p3_step_log where instance_id = @instance order by id", r => (r.GetString(0), r.GetString(1)), ("instance", instanceId));

    public Task<int> QuartzSchedulerCountAsync() => SingleAsync(QueryAsync("select count(*)::int from quartz.qrtz_scheduler_state", r => r.GetInt32(0)));

    public Task<int> QuartzPendingTriggerCountAsync() => SingleAsync(QueryAsync("select count(*)::int from quartz.qrtz_triggers", r => r.GetInt32(0)));

    public async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + timeout.Value;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(200);
        }
        Assert.Fail("Condition was not met before the timeout.");
    }

    public async Task<string> DefinitionNameOnHostAsync(ClusterHost host, string definitionId)
    {
        var scope = host.Services.CreateAsyncScope();
        await using (scope)
        {
            // A read through the caching definition store is what the runtime does
            // whenever it materializes a workflow to run it.
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var definition = await store.FindAsync(new WorkflowDefinitionFilter
            {
                DefinitionId = definitionId,
                VersionOptions = VersionOptions.Published,
            });
            return definition?.Name ?? "<none>";
        }
    }

    public async Task RenameDefinitionInDatabaseAsync(string definitionId, string newName)
    {
        // The Release import writes new truth behind every host's back; simulating that
        // with SQL keeps the write out of host A's own cache-invalidation notifications.
        await ExecuteAsync("""
            update "Elsa"."WorkflowDefinitions" set "Name" = @name
            where "DefinitionId" = @definition and "IsPublished" = true and "IsLatest" = true
            """, ("name", newName), ("definition", definitionId));
    }

    public async Task EvictDefinitionCacheOnHostAsync(ClusterHost host, string definitionId)
    {
        var scope = host.Services.CreateAsyncScope();
        await using (scope)
        {
            // The hook the refresh Endpoint calls on each host (ADR-0045): evict the
            // definition from the caching service layer, and trigger the store-level
            // token Elsa itself uses after writes — the two layers the runtime reads
            // definitions through.
            var cacheManager = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionCacheManager>();
            await cacheManager.EvictWorkflowDefinitionAsync(definitionId);
            var storeToken = typeof(Elsa.Workflows.Management.Stores.CachingWorkflowDefinitionStore).FullName!;
            await cacheManager.Cache.TriggerTokenAsync(storeToken);
        }
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var database = await OpenAsync(connection);
        await using var command = new NpgsqlCommand(sql, database);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> read, params (string Name, object Value)[] parameters)
    {
        await using var database = await OpenAsync(connection);
        await using var command = new NpgsqlCommand(sql, database);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await using var reader = await command.ExecuteReaderAsync();
        var results = new List<T>();
        while (await reader.ReadAsync())
            results.Add(read(reader));
        return results;
    }

    private static async Task<T> SingleAsync<T>(Task<List<T>> rows) => (await rows).Single();
}

/// <summary>A named Elsa host inside the cluster.</summary>
public sealed class ClusterHost(string name, IHost host) : IAsyncDisposable
{
    public string Name { get; } = name;
    public IServiceProvider Services => host.Services;
    public bool IsStopped { get; private set; }

    public async ValueTask DisposeAsync()
    {
        IsStopped = true;
        using (host)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await host.StopAsync(timeout.Token);
            }
            catch (Exception)
            {
                // Shutdown noise must not fail the spike.
            }
        }
    }
}

/// <summary>
/// Quartz's <see cref="Quartz.Logging.LogProvider"/> is process-static, and hosting two
/// hosts in one test process would otherwise leave it holding a disposed LoggerFactory
/// after a restart. The router always forwards to the most recently started host; in
/// production each host is its own process, so the static never outlives its factory.
/// </summary>
internal sealed class QuartzLogRouter : global::Quartz.Logging.ILogProvider
{
    private static volatile ILoggerFactory? target;
    private static readonly QuartzLogRouter Instance = new();

    public static void PointTo(ILoggerFactory factory)
    {
        target = factory;
        global::Quartz.Logging.LogProvider.SetCurrentLogProvider(Instance);
    }

    public global::Quartz.Logging.Logger GetLogger(string name)
    {
        var logger = (target ?? NullLoggerFactory.Instance).CreateLogger(name);
        return (level, message, exception, args) =>
        {
            logger.Log(Map(level), exception, message?.Invoke() ?? "", args);
            return true;
        };
    }

    public IDisposable OpenNestedContext(string message) => NoopDisposable.Instance;

    public IDisposable OpenMappedContext(string key, object value, bool destructure) => NoopDisposable.Instance;

    private static LogLevel Map(global::Quartz.Logging.LogLevel level) => level switch
    {
        global::Quartz.Logging.LogLevel.Trace => LogLevel.Trace,
        global::Quartz.Logging.LogLevel.Debug => LogLevel.Debug,
        global::Quartz.Logging.LogLevel.Info => LogLevel.Information,
        global::Quartz.Logging.LogLevel.Warn => LogLevel.Warning,
        global::Quartz.Logging.LogLevel.Error => LogLevel.Error,
        _ => LogLevel.Critical,
    };

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Writes one row per executed workflow step, outside Elsa's stores, so tests observe
/// what actually ran on which host.
/// </summary>
internal sealed class StepRecorder(string hostName, string connectionString)
{
    public async Task RecordAsync(string instanceId, string step)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("insert into p3_step_log (instance_id, step, host) values (@instance, @step, @host)", connection);
        command.Parameters.AddWithValue("instance", instanceId);
        command.Parameters.AddWithValue("step", step);
        command.Parameters.AddWithValue("host", hostName);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>Pauses the workflow until the P3 stimulus arrives; the bookmark is what survives restarts.</summary>
public sealed class WaitForP3Event : Activity
{
    public Input<string> EventName { get; set; } = default!;

    protected override void Execute(ActivityExecutionContext context) =>
        context.CreateBookmark(context.Get(EventName), includeActivityInstanceId: false);
}

/// <summary>Records that this step executed on this host.</summary>
public sealed class RecordStep : CodeActivity
{
    public RecordStep()
    {
    }

    public RecordStep(string step) => Step = new Input<string>(step);

    public Input<string> Step { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var recorder = context.GetRequiredService<StepRecorder>();
        await recorder.RecordAsync(context.WorkflowExecutionContext.Id, context.Get(Step));
    }
}

/// <summary>Waits for a stimulus, then records one step: proves exactly-once across hosts.</summary>
public sealed class P3WaitingWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "P3 waiting";
        builder.Root = new Sequence
    {
        Activities =
        {
            new WaitForP3Event { EventName = new Input<string>("P3Event") },
            new RecordStep("after-wait"),
        },
    };
    }
}

/// <summary>Delays through the scheduler, then records one step: proves clustered timers fire once.</summary>
public sealed class P3DelayWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "P3 delay";
        builder.Root = new Sequence
        {
            Activities =
            {
                Delay.FromSeconds(3),
                new RecordStep("after-delay"),
            },
        };
    }
}
