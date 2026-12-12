using System.Text.Json;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Elsa.Common.Models;
using Elsa.Scheduling.Activities;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Extensions;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Quartz;
using Quartz.Listener;

namespace EgxGenesis.Api.Tests.Workflows;

// Launched from the test assembly with private stdin/stdout pipes. Each worker owns
// its Elsa services, Quartz scheduler and process-local caches.
internal static class TwoHostElsaWorker
{
    internal const string ConnectionVariable = "EGX_P3_TEST_DATABASE";
    internal const string WaitActivity = "after-wait";
    internal const string UpdatedWaitActivity = "after-wait-v2";
    internal const string DelayActivity = "after-delay";
    internal const string EventName = "P3Event";
    internal const string HumanTaskCompletedActivity = "human-task-completed";
    internal const string ApprovedActivity = "approved";
    internal static readonly Guid HumanTaskApplicationId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    internal static readonly Guid HumanTaskAssigneeId = Guid.Parse("66666666-6666-6666-6666-666666666667");
    internal static readonly Guid HumanTaskApproverId = Guid.Parse("66666666-6666-6666-6666-666666666668");

    public static async Task Main(string[] args)
    {
        // The Disclosure proof still runs its own runtime in an independent process.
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

        await using var host = WorkerHost.Build(
            [
                $"--Workflows:ConnectionString={connection}",
                $"--Workflows:ResumePollInterval={Environment.GetEnvironmentVariable("EGX_TEST_RESUME_INTERVAL") ?? "00:00:00.1"}",
                "--Logging:LogLevel:Default=Warning",
            ],
            services =>
            {
                services.AddActivity<WaitForP3Event>()
                    .AddActivity<HumanTaskActivity>()
                    .AddActivity<RecordActivity>()
                    .AddSingleton(new ActivityRecorder(args[0], connection));
                var workflows = services.Single(descriptor => descriptor.ServiceType == typeof(IWorkflows));
                services.Remove(workflows);
                services.AddSingleton<IWorkflows>(provider =>
                    new CrashAfterOpenWorkflows((IWorkflows)workflows.ImplementationFactory!(provider)));
                services.Configure<RuntimeOptions>(options =>
                {
                    options.Workflows[nameof(P3WaitingWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P3WaitingWorkflow());
                    options.Workflows[nameof(P3DelayWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P3DelayWorkflow());
                    options.Workflows[nameof(P3CrashDelayWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P3CrashDelayWorkflow());
                    options.Workflows[nameof(P66HumanTaskWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P66HumanTaskWorkflow());
                    options.Workflows[nameof(P67ReplayHumanTaskWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P67ReplayHumanTaskWorkflow());
                    options.Workflows[nameof(P67FlowchartWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P67FlowchartWorkflow());
                });
            });
        await host.StartAsync();
        var scheduler = await host.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
        scheduler.ListenerManager.AddTriggerListener(new FireRecorder(args[0], connection));
        await protocol.WriteLineAsync(scheduler.SchedulerInstanceId);
        await protocol.WriteLineAsync(host.Urls.Single());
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

            case "start-human-task":
                var humanTaskRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var humanTaskClient = await humanTaskRuntime.CreateClientAsync();
                var humanTask = await humanTaskClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        nameof(P66HumanTaskWorkflow), VersionOptions.Published),
                    Input = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                    },
                });
                return humanTask.WorkflowInstanceId;

            case "start-replay-human-task":
                var replayRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var replayClient = await replayRuntime.CreateClientAsync();
                var replay = await replayClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        nameof(P67ReplayHumanTaskWorkflow), VersionOptions.Published),
                    Input = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                    },
                    Variables = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                    },
                });
                return replay.WorkflowInstanceId;

            case "start-flowchart":
                var flowchartRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var flowchartClient = await flowchartRuntime.CreateClientAsync();
                var flowchart = await flowchartClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        nameof(P67FlowchartWorkflow), VersionOptions.Published),
                    Input = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                    },
                    Variables = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                    },
                });
                return flowchart.WorkflowInstanceId;

            case "arm-crash":
                CrashAfterOpenWorkflows.Armed = true;
                return null;

            case "reconcile":
                await services.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();
                return null;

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

            case "activities":
                var activities = services.GetRequiredService<IActivityRegistry>().ListAll();
                return JsonSerializer.Serialize(activities.Select(activity => activity.TypeName));

            case "store-name":
                var definition = await services.GetRequiredService<IWorkflowDefinitionStore>().FindAsync(
                    new WorkflowDefinitionFilter { DefinitionId = command[1], VersionOptions = VersionOptions.Published });
                return definition?.Name;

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

public class P3WaitingWorkflow : WorkflowBase
{
    protected virtual string CompletedActivity => TwoHostElsaWorker.WaitActivity;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "P3 waiting";
        builder.Root = new Sequence
        {
            Activities = { new WaitForP3Event(), new RecordActivity(CompletedActivity) },
        };
    }
}

public sealed class P3UpdatedWaitingWorkflow : P3WaitingWorkflow
{
    protected override string CompletedActivity => TwoHostElsaWorker.UpdatedWaitActivity;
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

public sealed class P3CrashDelayWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Timer with scheduling worker failure";
        builder.Root = new Sequence
        {
            Activities = { Delay.FromSeconds(25), new RecordActivity(TwoHostElsaWorker.DelayActivity) },
        };
    }
}


public sealed class P66HumanTaskWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P66HumanTaskWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new HumanTaskActivity
                {
                    TaskName = new Input<string>("Review disclosure"),
                    AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
                },
                new RecordActivity(TwoHostElsaWorker.HumanTaskCompletedActivity),
            },
        };
    }
}

// #67 crash test: the first bookmark is committed, then the resumed execution opens the
// Human Task and dies before Elsa commits the Human Task bookmark. Replaying the stimulus
// must not create a second task.
public sealed class P67ReplayHumanTaskWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P67ReplayHumanTaskWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new WaitForP3Event(),
                new HumanTaskActivity
                {
                    TaskName = new Input<string>("Review after replay"),
                    AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
                },
                new RecordActivity(TwoHostElsaWorker.HumanTaskCompletedActivity),
            },
        };
    }
}

// #67 criterion 2: a two-step Flowchart where the Approver's outcome decides the route.
// Accept continues to the recorded step, Return goes back to a new Preparer Human Task,
// and Reject has no outbound connection, so the Workflow Instance ends.
public sealed class P67FlowchartWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P67FlowchartWorkflow);
        var preparer = new HumanTaskActivity
        {
            TaskName = new Input<string>("Prepare disclosure"),
            AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
        };
        var approver = new HumanTaskActivity
        {
            TaskName = new Input<string>("Approve disclosure"),
            AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskApproverId),
        };
        var approved = new RecordActivity(TwoHostElsaWorker.ApprovedActivity);
        builder.Root = new Flowchart
        {
            Start = preparer,
            Activities = { preparer, approver, approved },
            Connections =
            {
                new Connection(new Endpoint(preparer, HumanTaskOutcomes.Accept), new Endpoint(approver)),
                new Connection(new Endpoint(approver, HumanTaskOutcomes.Accept), new Endpoint(approved)),
                new Connection(new Endpoint(approver, HumanTaskOutcomes.Return), new Endpoint(preparer)),
                // Reject: deliberately no outbound connection, so the path ends.
            },
        };
    }
}


// Armed only by an explicit worker command; the row is committed by the real module first.
internal sealed class CrashAfterOpenWorkflows(IWorkflows inner) : IWorkflows
{
    internal static volatile bool Armed;

    public Task<Guid> Start(string definitionId, Guid actorId) => inner.Start(definitionId, actorId);

    public async Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole,
        string assignmentRule, string name, string workflowInstanceId, string activityId,
        string activityInstanceId, IReadOnlyCollection<string>? distinctFromActivityIds = null,
        string? escalationRole = null, CancellationToken cancellationToken = default)
    {
        var id = await inner.OpenTask(applicationId, assigneeId, assignmentRole, assignmentRule, name,
            workflowInstanceId, activityId, activityInstanceId, distinctFromActivityIds, escalationRole,
            cancellationToken);
        if (Armed)
            Environment.FailFast("P67: crash between the Human Task row and the Elsa bookmark.");
        return id;
    }

    public Task<Guid> OpenUnresolvedTask(Guid applicationId, string escalationRole, string name,
        string workflowInstanceId, string activityId, string activityInstanceId,
        CancellationToken cancellationToken = default) =>
        inner.OpenUnresolvedTask(applicationId, escalationRole, name, workflowInstanceId, activityId,
            activityInstanceId, cancellationToken);

    public Task<HumanTaskActionResult> ClaimTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default) =>
        inner.ClaimTask(applicationId, taskId, actorId, groups, revision, cancellationToken);

    public Task<HumanTaskActionResult> ReleaseTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, CancellationToken cancellationToken = default) =>
        inner.ReleaseTask(applicationId, taskId, actorId, revision, cancellationToken);

    public Task<HumanTaskActionResult> ReassignTask(Guid applicationId, Guid taskId, Guid actorId,
        Guid? assigneeId, string? assignmentRole, string assignmentRule, int revision,
        CancellationToken cancellationToken = default) =>
        inner.ReassignTask(applicationId, taskId, actorId, assigneeId, assignmentRole, assignmentRule, revision,
            cancellationToken);

    public Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, string outcome,
        CancellationToken cancellationToken = default) =>
        inner.CompleteTask(applicationId, taskId, actorId, groups, revision, outcome, cancellationToken);

    public Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default) => inner.Inbox(actorId, groups, cancellationToken);
}
