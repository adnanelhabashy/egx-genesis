using System.Text.Json;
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
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Distributed.Extensions;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Medallion.Threading.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Quartz;
using Quartz.Listener;

namespace EgxGenesis.Api.Tests.Spikes.TwoHosts;

// Launched from the test assembly with private stdin/stdout pipes. Each worker owns
// its Elsa services, Quartz scheduler and process-local caches.
internal static class TwoHostElsaWorker
{
    internal const string ConnectionVariable = "EGX_P3_TEST_DATABASE";
    internal const string WaitActivity = "after-wait";
    internal const string DelayActivity = "after-delay";
    internal const string EventName = "P3Event";

    public static async Task Main(string[] args)
    {
        // The same assembly hosts every isolated Phase 0 worker process; the issue #53
        // Disclosure slice selects its own runtime here without touching the P3 protocol.
        if (Environment.GetEnvironmentVariable(EgxGenesis.Api.Tests.Spikes.Disclosure.DisclosureWorker.SwitchVariable) is not null)
        {
            await EgxGenesis.Api.Tests.Spikes.Disclosure.DisclosureWorker.Main(args);
            return;
        }

        if (args.Length != 1)
            throw new ArgumentException("Expected one P3 worker name.");

        var connection = Environment.GetEnvironmentVariable(ConnectionVariable)
            ?? throw new InvalidOperationException("A P3 test database is required.");
        var protocol = Console.Out;
        Console.SetOut(Console.Error);

        using var host = BuildHost(args[0], connection);
        await host.StartAsync();
        var scheduler = await host.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
        scheduler.ListenerManager.AddTriggerListener(new FireRecorder(args[0], connection));
        await protocol.WriteLineAsync(scheduler.SchedulerInstanceId);
        await protocol.FlushAsync();

        while (await Console.In.ReadLineAsync() is { } line)
        {
            var command = JsonSerializer.Deserialize<string[]>(line)!;
            try
            {
                var value = await ExecuteAsync(host.Services, command);
                await protocol.WriteLineAsync(JsonSerializer.Serialize(new WorkerReply(value)));
            }
            catch (Exception exception)
            {
                await protocol.WriteLineAsync(JsonSerializer.Serialize(new WorkerReply(null, exception.GetType().Name, exception.Message)));
            }
            await protocol.FlushAsync();
        }

        await host.StopAsync();
    }

    private static IHost BuildHost(string name, string connection)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.AddFilter(level => level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        builder.Services.AddSingleton(new ActivityRecorder(name, connection));
        builder.Services.AddElsa(elsa =>
        {
            elsa
                .UseWorkflowManagement(management =>
                {
                    management.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
                    management.UseCache();
                })
                .UseWorkflowRuntime(runtime =>
                {
                    runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
                    runtime.UseDistributedRuntime();
                    runtime.DistributedLockProvider = _ => new PostgresDistributedSynchronizationProvider(connection);
                    runtime.DistributedLockingOptions = options => options.LockAcquisitionTimeout = TimeSpan.FromSeconds(2);
                })
                .UseScheduling(scheduling => scheduling.UseQuartzScheduler())
                .AddWorkflow<P3WaitingWorkflow>()
                .AddWorkflow<P3DelayWorkflow>()
                .AddActivity<WaitForP3Event>()
                .AddActivity<RecordActivity>();
            elsa.UseQuartz(quartz => quartz.UsePostgreSql(connection, useClustering: true));
        });
        return builder.Build();
    }

    private static async Task<string?> ExecuteAsync(IServiceProvider services, string[] command)
    {
        await using var scope = services.CreateAsyncScope();
        services = scope.ServiceProvider;
        switch (command[0])
        {
            case "start":
                var runtime = services.GetRequiredService<IWorkflowRuntime>();
                var client = await runtime.CreateClientAsync();
                var result = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(command[1], VersionOptions.Published),
                });
                return result.WorkflowInstanceId;

            case "bookmark":
                var bookmarks = await services.GetRequiredService<IBookmarkStore>().FindManyAsync(
                    new BookmarkFilter { WorkflowInstanceId = command[1] });
                return bookmarks.Single().Id;

            case "resume":
                var resumeClient = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(command[1]);
                await resumeClient.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = command[2] });
                return null;

            case "status":
                var instance = await services.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
                    new WorkflowInstanceFilter { Id = command[1] });
                return instance?.SubStatus.ToString();

            case "stimulus":
                var sender = services.GetRequiredService<IStimulusSender>();
                await sender.SendAsync(typeof(WaitForP3Event).FullName!, EventName,
                    new StimulusMetadata { WorkflowInstanceId = command[1] });
                return null;

            case "store-name":
                var definition = await services.GetRequiredService<IWorkflowDefinitionStore>().FindAsync(
                    new WorkflowDefinitionFilter { DefinitionId = command[1], VersionOptions = VersionOptions.Published });
                return definition?.Name;

            case "refresh":
                var cache = services.GetRequiredService<IWorkflowDefinitionCacheManager>();
                if (command[2] is "service" or "both")
                    await cache.EvictWorkflowDefinitionAsync(command[1]);
                if (command[2] is "store" or "both")
                    await cache.Cache.TriggerTokenAsync(typeof(CachingWorkflowDefinitionStore).FullName!);
                return null;

            default:
                throw new ArgumentException($"Unknown P3 command: {command[0]}");
        }
    }

    private sealed class FireRecorder(string host, string connection) : TriggerListenerSupport
    {
        public override string Name => "p3-trigger-recorder";

        public override async Task TriggerFired(Quartz.ITrigger trigger, IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            await using var database = new NpgsqlConnection(connection);
            await database.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                "insert into p3_trigger_log (trigger_name, trigger_group, host) values (@name, @group, @host)", database);
            command.Parameters.AddWithValue("name", trigger.Key.Name);
            command.Parameters.AddWithValue("group", trigger.Key.Group);
            command.Parameters.AddWithValue("host", host);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

internal sealed record WorkerReply(string? Value, string? Error = null, string? Message = null);

internal sealed class ActivityRecorder(string host, string connection)
{
    public async Task RecordAsync(string instance, string activity, CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "insert into p3_activity_log (instance_id, activity, host) values (@instance, @activity, @host)", database);
        command.Parameters.AddWithValue("instance", instance);
        command.Parameters.AddWithValue("activity", activity);
        command.Parameters.AddWithValue("host", host);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class WaitForP3Event : Activity
{
    protected override void Execute(ActivityExecutionContext context) =>
        context.CreateBookmark(TwoHostElsaWorker.EventName, includeActivityInstanceId: false);
}

public sealed class RecordActivity : CodeActivity
{
    public RecordActivity()
    {
    }

    public RecordActivity(string name) => ActivityName = new Input<string>(name);

    public Input<string> ActivityName { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var name = context.Get(ActivityName) ?? throw new InvalidOperationException("The P3 Activity requires a name.");
        await context.GetRequiredService<ActivityRecorder>().RecordAsync(
            context.WorkflowExecutionContext.Id, name, context.CancellationToken);
    }
}

public sealed class P3WaitingWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "P3 waiting";
        builder.Root = new Sequence
        {
            Activities = { new WaitForP3Event(), new RecordActivity(TwoHostElsaWorker.WaitActivity) },
        };
    }
}

public sealed class P3DelayWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "P3 delay";
        builder.Root = new Sequence
        {
            Activities = { Delay.FromSeconds(8), new RecordActivity(TwoHostElsaWorker.DelayActivity) },
        };
    }
}
