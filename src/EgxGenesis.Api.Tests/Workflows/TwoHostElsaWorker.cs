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
    // #176: the cluster seeds this Release and this record; a step names both.
    internal const int HumanTaskReleaseNo = 1;
    internal static readonly Guid HumanTaskRecordId = Guid.Parse("66666666-6666-6666-6666-666666666669");

    public static async Task Main(string[] args)
    {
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
                "--Workflows:TimerPollInterval=00:10:00",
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
                    options.Workflows[nameof(P176TwoFormsWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P176TwoFormsWorkflow());
                    options.Workflows[nameof(P176ReturnWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P176ReturnWorkflow());
                    options.Workflows[nameof(P249RecordUpdateWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P249RecordUpdateWorkflow());
                    options.Workflows[nameof(P249RuleWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P249RuleWorkflow());
                    options.Workflows[nameof(P249DeniedWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P249DeniedWorkflow());
                    options.Workflows[nameof(P249OwnRecordWorkflow)] = _ => ValueTask.FromResult<IWorkflow>(new P249OwnRecordWorkflow());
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
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
                    },
                    Variables = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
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
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
                    },
                    Variables = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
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
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
                    },
                    Variables = new Dictionary<string, object>
                    {
                        ["ApplicationId"] = HumanTaskApplicationId,
                        ["ReleaseNo"] = HumanTaskReleaseNo,
                        ["RecordId"] = HumanTaskRecordId,
                    },
                });
                return flowchart.WorkflowInstanceId;

            case "start-two-forms":
                var twoFormsRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var twoFormsClient = await twoFormsRuntime.CreateClientAsync();
                var twoForms = await twoFormsClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        nameof(P176TwoFormsWorkflow), VersionOptions.Published),
                    Input = HumanTaskInstanceInput(),
                    Variables = HumanTaskInstanceInput(),
                });
                return twoForms.WorkflowInstanceId;

            case "start-return":
                var returnRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var returnClient = await returnRuntime.CreateClientAsync();
                var returnedInstance = await returnClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        nameof(P176ReturnWorkflow), VersionOptions.Published),
                    Input = HumanTaskInstanceInput(),
                    Variables = HumanTaskInstanceInput(),
                });
                return returnedInstance.WorkflowInstanceId;

            // #249: start a Record Activity Workflow on one Business Record.
            case "start-record-update":
            case "start-rule":
            case "start-denied":
            case "start-own-record":
                var recordRuntime = services.GetRequiredService<IWorkflowRuntime>();
                var recordClient = await recordRuntime.CreateClientAsync();
                var recordWorkflow = command[0] switch
                {
                    "start-rule" => nameof(P249RuleWorkflow),
                    "start-denied" => nameof(P249DeniedWorkflow),
                    "start-own-record" => nameof(P249OwnRecordWorkflow),
                    _ => nameof(P249RecordUpdateWorkflow),
                };
                var recordId = Guid.Parse(command[1]);
                var recordInstance = await recordClient.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(
                        recordWorkflow, VersionOptions.Published),
                    Input = RecordInstanceInput(recordId),
                    Variables = RecordInstanceInput(recordId),
                });
                return recordInstance.WorkflowInstanceId;

            // #249: the same Activity write twice; the second call returns the stored outcome.
            case "write-record":
            case "replay-record":
            {
                var recordActivities = services.GetRequiredService<IRecordActivities>();
                var record = Guid.Parse(command[1]);
                var instanceId = Guid.NewGuid().ToString("N");
                var activityId = Guid.NewGuid().ToString("N");
                var data = new Dictionary<string, string>
                {
                    ["status"] = """{"t":"string","v":"accepted"}""",
                };
                var first = await recordActivities.WriteAsync(HumanTaskApplicationId, HumanTaskReleaseNo,
                    nameof(P249RecordUpdateWorkflow), instanceId, activityId, "Disclosure", record, 0, data);
                if (command[0] == "write-record")
                    return $"{first.Revision}";
                var second = await recordActivities.WriteAsync(HumanTaskApplicationId, HumanTaskReleaseNo,
                    nameof(P249RecordUpdateWorkflow), instanceId, activityId, "Disclosure", record, 0, data);
                return $"{first.Revision}/{second.Revision}";
            }

            case "arm-crash":
                CrashAfterOpenWorkflows.Armed = true;
                return null;

            case "reconcile":
                await services.GetRequiredService<IWorkflowResumeProcessor>().ReconcileAsync();
                return null;

            // #83: fire due Human Task timers at a fixed instant on both hosts.
            case "tick-timers":
                return (await services.GetRequiredService<IReminderWorker>().TickAsync(
                    DateTimeOffset.Parse(command[1], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind))).ToString();

            // #178: fire an Entry Point's cron at a fixed minute, and drive the start claim.
            case "fire-schedule":
                await services.GetRequiredService<IEntryPointSchedule>().FireAsync(
                    DateTimeOffset.Parse(command[1], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind));
                return null;

            case "publish-entry-point-workflow":
            {
                var entryPointTenants = services.GetRequiredService<Elsa.Common.Multitenancy.ITenantScopeFactory>();
                await using var entryPointTenant = entryPointTenants.CreateScope(new Elsa.Common.Multitenancy.Tenant
                {
                    Id = command[1],
                    Name = command[1],
                });
                var entryPointPublisher = entryPointTenant.ServiceProvider
                    .GetRequiredService<IWorkflowDefinitionPublisher>();
                var entryPointDraft = await entryPointPublisher.NewAsync(new Elsa.Workflows.Activities.Sequence());
                var entryPointPublished = await entryPointPublisher.PublishAsync(entryPointDraft);
                if (!entryPointPublished.Succeeded)
                    throw new InvalidOperationException(string.Join("; ",
                        entryPointPublished.ValidationErrors.Select(error => error.Message)));
                var entryPointDefinition = await entryPointTenant.ServiceProvider
                    .GetRequiredService<IWorkflowDefinitionStore>()
                    .FindAsync(new WorkflowDefinitionFilter
                    {
                        DefinitionId = entryPointDraft.DefinitionId,
                        VersionOptions = Elsa.Common.Models.VersionOptions.Published,
                    }) ?? throw new InvalidOperationException("The Entry Point workflow did not publish.");
                return JsonSerializer.Serialize(new
                {
                    definitionId = entryPointDefinition.DefinitionId,
                    version = entryPointDefinition.Version,
                    versionId = entryPointDefinition.Id,
                });
            }

            case "process-starts":
                await services.GetRequiredService<IWorkflowStartProcessor>().ProcessPendingAsync();
                return null;

            case "reconcile-starts":
                await services.GetRequiredService<IEntryPointStarts>().ReconcileStartsAsync();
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

    private static Dictionary<string, object> HumanTaskInstanceInput() => new()
    {
        ["ApplicationId"] = HumanTaskApplicationId,
        ["ReleaseNo"] = HumanTaskReleaseNo,
        ["RecordId"] = HumanTaskRecordId,
    };

    private static Dictionary<string, object> RecordInstanceInput(Guid recordId) => new()
    {
        ["ApplicationId"] = HumanTaskApplicationId,
        ["ReleaseNo"] = HumanTaskReleaseNo,
        ["RecordId"] = recordId,
    };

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
                    FormKey = new Input<string>("review"),
                    AllowedOutcomes = new Input<string[]>(HumanTaskOutcomes.All),
                    RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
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
                    FormKey = new Input<string>("review"),
                    AllowedOutcomes = new Input<string[]>(HumanTaskOutcomes.All),
                    RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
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
            FormKey = new Input<string>("review"),
            AllowedOutcomes = new Input<string[]>(HumanTaskOutcomes.All),
            RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
        };
        var approver = new HumanTaskActivity
        {
            TaskName = new Input<string>("Approve disclosure"),
            AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskApproverId),
            FormKey = new Input<string>("approval"),
            AllowedOutcomes = new Input<string[]>(HumanTaskOutcomes.All),
            RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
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


// #176: two steps of one Workflow show two different Forms on the same Business Record.
public sealed class P176TwoFormsWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P176TwoFormsWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new HumanTaskActivity
                {
                    Id = "first",
                    TaskName = new Input<string>("First step"),
                    AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
                    FormKey = new Input<string>("review"),
                    AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
                    RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
                },
                new HumanTaskActivity
                {
                    Id = "second",
                    TaskName = new Input<string>("Second step"),
                    AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
                    FormKey = new Input<string>("approval"),
                    AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
                    RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
                },
            },
        };
    }
}

// #176: the Approver's Return lands on a step assigned to the actor of the Preparer step.
public sealed class P176ReturnWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P176ReturnWorkflow);
        var preparer = new HumanTaskActivity
        {
            Id = "preparer",
            TaskName = new Input<string>("Prepare disclosure"),
            AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
            FormKey = new Input<string>("review"),
            AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
            RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
        };
        var approver = new HumanTaskActivity
        {
            Id = "approver",
            TaskName = new Input<string>("Approve disclosure"),
            AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskApproverId),
            FormKey = new Input<string>("approval"),
            AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return]),
            RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
        };
        var corrector = new HumanTaskActivity
        {
            Id = "corrector",
            TaskName = new Input<string>("Correct disclosure"),
            AssignmentRule = new Input<string>("actor-of-step:preparer"),
            FormKey = new Input<string>("review"),
            AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
            RecordId = new Input<Guid>(TwoHostElsaWorker.HumanTaskRecordId),
        };
        var approved = new RecordActivity(TwoHostElsaWorker.ApprovedActivity);
        builder.Root = new Flowchart
        {
            Start = preparer,
            Activities = { preparer, approver, corrector, approved },
            Connections =
            {
                new Connection(new Endpoint(preparer, HumanTaskOutcomes.Accept), new Endpoint(approver)),
                new Connection(new Endpoint(approver, HumanTaskOutcomes.Accept), new Endpoint(approved)),
                new Connection(new Endpoint(approver, HumanTaskOutcomes.Return), new Endpoint(corrector)),
            },
        };
    }
}

// #249: the first step writes status=accepted with no prior Get, so the Activity re-reads
// the record's revision once; the write is recorded as the Workflow's own.
public sealed class P249RecordUpdateWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P249RecordUpdateWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new UpdateRecordActivity
                {
                    Entity = new Input<string>("Disclosure"),
                    Data = new Input<IDictionary<string, string>>(new Dictionary<string, string>
                    {
                        ["status"] = """{"lit":{"t":"string","v":"accepted"}}""",
                    }),
                },
            },
        };
    }
}

// #249: a Get Record step then a Rule that branches on the record's own amount field.
public sealed class P249RuleWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P249RuleWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new GetRecordActivity
                {
                    Entity = new Input<string>("Disclosure"),
                    Fields = new Input<string[]>(["status", "amount"]),
                },
                new UpdateRecordActivity
                {
                    Entity = new Input<string>("Disclosure"),
                    Data = new Input<IDictionary<string, string>>(new Dictionary<string, string>
                    {
                        ["status"] = """
                            {"op":"if","args":[
                                {"op":"gt","args":[{"field":"amount"},{"lit":{"t":"decimal","v":"100"}}]},
                                {"lit":{"t":"string","v":"accepted"}},
                                {"lit":{"t":"string","v":"rejected"}}]}
                            """,
                    }),
                },
            },
        };
    }
}

// #249: a Workflow whose principal the Release's RolePermissions do not grant.
public sealed class P249DeniedWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P249DeniedWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new UpdateRecordActivity
                {
                    Entity = new Input<string>("Disclosure"),
                    Data = new Input<IDictionary<string, string>>(new Dictionary<string, string>
                    {
                        ["status"] = """{"lit":{"t":"string","v":"accepted"}}""",
                    }),
                },
            },
        };
    }
}

// #249: a Human Task step opens on the record, then its own Workflow writes it.
public sealed class P249OwnRecordWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(P249OwnRecordWorkflow);
        builder.Root = new Sequence
        {
            Activities =
            {
                new HumanTaskActivity
                {
                    TaskName = new Input<string>("Review for the record update"),
                    AssigneeId = new Input<Guid>(TwoHostElsaWorker.HumanTaskAssigneeId),
                    FormKey = new Input<string>("review"),
                    AllowedOutcomes = new Input<string[]>([HumanTaskOutcomes.Accept]),
                },
                new UpdateRecordActivity
                {
                    Entity = new Input<string>("Disclosure"),
                    Data = new Input<IDictionary<string, string>>(new Dictionary<string, string>
                    {
                        ["status"] = """{"lit":{"t":"string","v":"accepted"}}""",
                    }),
                },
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
        string activityInstanceId, string formKey, int formVersion, Guid recordId,
        IReadOnlyCollection<string> allowedOutcomes, DateTimeOffset? dueAt = null,
        IReadOnlyList<int>? reminderOffsetsMinutes = null, int? escalationAfterMinutes = null,
        IReadOnlyCollection<string>? distinctFromActivityIds = null, string? escalationRole = null,
        bool isSubmissionPoint = false, IReadOnlyCollection<string>? commentRequiredOutcomes = null,
        IReadOnlyDictionary<string, string>? fieldAccess = null,
        CancellationToken cancellationToken = default,
        EgxGenesis.Modules.Records.SignatureStepSnapshot? signature = null,
        EmailApprovalStepSnapshot? emailApproval = null)
    {
        var id = await inner.OpenTask(applicationId, assigneeId, assignmentRole, assignmentRule, name,
            workflowInstanceId, activityId, activityInstanceId, formKey, formVersion, recordId,
            allowedOutcomes, dueAt, reminderOffsetsMinutes, escalationAfterMinutes,
            distinctFromActivityIds, escalationRole, isSubmissionPoint, commentRequiredOutcomes,
            fieldAccess, cancellationToken, signature, emailApproval);
        if (Armed)
            Environment.FailFast("P67: crash between the Human Task row and the Elsa bookmark.");
        return id;
    }

    public Task<Guid> OpenUnresolvedTask(Guid applicationId, string escalationRole, string name,
        string workflowInstanceId, string activityId, string activityInstanceId,
        string assignmentRule = "requesters-manager", CancellationToken cancellationToken = default) =>
        inner.OpenUnresolvedTask(applicationId, escalationRole, name, workflowInstanceId, activityId,
            activityInstanceId, assignmentRule, cancellationToken);

    public Task<EgxGenesis.Modules.Records.TaskAttachmentPin?> ResolveTaskAttachmentAsync(
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups,
        Guid attachmentId, CancellationToken cancellationToken = default) =>
        inner.ResolveTaskAttachmentAsync(applicationId, taskId, actorId, groups, attachmentId,
            cancellationToken);

    public Task<EgxGenesis.Modules.Records.TaskAttachmentPin?> ResolveTaskScopeAsync(
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default) =>
        inner.ResolveTaskScopeAsync(applicationId, taskId, actorId, groups, cancellationToken);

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
        IReadOnlyCollection<string> groups, int revision, string outcome, JsonElement? data = null,
        string? comment = null, CancellationToken cancellationToken = default,
        EgxGenesis.Persistence.ApplicationTransaction? transaction = null,
        EgxGenesis.Modules.Records.SignatureSubmission? signature = null,
        string? actorDisplayName = null, EmailApprovalDecision? emailApproval = null) =>
        inner.CompleteTask(applicationId, taskId, actorId, groups, revision, outcome, data, comment,
            cancellationToken, transaction, signature, actorDisplayName, emailApproval);

    public Task<EmailApprovalIssueResult> IssueEmailApprovalAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        inner.IssueEmailApprovalAsync(applicationId, taskId, actorId, groups, cancellationToken);

    public Task<EmailApprovalSourceStatus> ValidateEmailApprovalAsync(Guid applicationId, Guid taskId,
        Guid approverId, int assignmentRevision, EmailApprovalBinding binding,
        CancellationToken cancellationToken = default) =>
        inner.ValidateEmailApprovalAsync(applicationId, taskId, approverId, assignmentRevision, binding,
            cancellationToken);

    public Task<EmailApprovalReceipt?> GetEmailApprovalReceiptAsync(Guid applicationId, Guid taskId,
        Guid approverId, CancellationToken cancellationToken = default) =>
        inner.GetEmailApprovalReceiptAsync(applicationId, taskId, approverId, cancellationToken);

    public Task<AdminEnrollmentStarted> StartAdminTotpEnrollmentAsync(Guid applicationId, Guid userId,
        Guid adminId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null) =>
        inner.StartAdminTotpEnrollmentAsync(applicationId, userId, adminId, cancellationToken, audit);

    public Task<EgxGenesis.Modules.Workflows.SignaturePageResult> GetSignaturePageAsync(
        Guid applicationId, Guid taskId, Guid actorId, IReadOnlyCollection<string> groups,
        int pageNumber, CancellationToken cancellationToken = default,
        EgxGenesis.Modules.Workflows.EmailApprovalBinding? expectedBinding = null) =>
        inner.GetSignaturePageAsync(applicationId, taskId, actorId, groups, pageNumber,
            cancellationToken, expectedBinding);

    public Task<EgxGenesis.Modules.Records.SignedCopyBytes> GetSignedCopyAsync(Guid applicationId,
        Guid taskId, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default) =>
        inner.GetSignedCopyAsync(applicationId, taskId, actorId, groups, cancellationToken);

    public Task<StepTaskMatch?> FindStepTaskAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid recordId, string activityId,
        CancellationToken cancellationToken = default) =>
        inner.FindStepTaskAsync(applicationId, actorId, groups, recordId, activityId, cancellationToken);

    public Task<HumanTaskStep?> GetTaskAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        inner.GetTaskAsync(applicationId, taskId, actorId, groups, cancellationToken);

    public Task<bool> IsEscalationRoleHolderAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        inner.IsEscalationRoleHolderAsync(applicationId, taskId, actorId, groups, cancellationToken);

    public Task<IReadOnlySet<string>> StepHiddenFieldsAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken = default) =>
        inner.StepHiddenFieldsAsync(applicationId, taskId, cancellationToken);

    public Task<HumanTaskActionResult> SaveTaskProgress(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, JsonElement data,
        CancellationToken cancellationToken = default) =>
        inner.SaveTaskProgress(applicationId, taskId, actorId, groups, revision, data, cancellationToken);

    public Task<bool> HasOpenTaskForRecordAsync(Guid applicationId, Guid recordId, Guid actorId,
        CancellationToken cancellationToken = default) =>
        inner.HasOpenTaskForRecordAsync(applicationId, recordId, actorId, cancellationToken);

    public Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        Guid? applicationId = null, int take = 50, int skip = 0, string? state = null,
        CancellationToken cancellationToken = default) =>
        inner.Inbox(actorId, groups, applicationId, take, skip, state, cancellationToken);

    public Task<IReadOnlyList<HumanTaskInfo>> ListTasksAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid? assigneeId, string? state,
        IReadOnlyCollection<Guid>? taskIds = null, CancellationToken cancellationToken = default) =>
        inner.ListTasksAsync(applicationId, actorId, groups, assigneeId, state, taskIds, cancellationToken);

    public Task<AssignableRoleHolders?> ListAssignableHoldersAsync(Guid applicationId, Guid taskId,
        Guid actorId, IReadOnlyCollection<string> groups, string? role,
        CancellationToken cancellationToken = default) =>
        inner.ListAssignableHoldersAsync(applicationId, taskId, actorId, groups, role, cancellationToken);

    public Task<HumanTaskActionResult> ForceReleaseTaskAsync(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default) =>
        inner.ForceReleaseTaskAsync(applicationId, taskId, actorId, groups, revision, cancellationToken);

    public Task<IReadOnlyList<WorkflowInstanceRow>> ListInstancesAsync(Guid applicationId, int? release,
        string? step, string? state, int take, int skip, CancellationToken cancellationToken = default) =>
        inner.ListInstancesAsync(applicationId, release, step, state, take, skip, cancellationToken);

    public Task MarkInstanceAsync(Guid applicationId, string instanceId, string? currentStep = null,
        string? state = null, Guid? cancelledBy = null, DateTimeOffset? finishedAt = null,
        CancellationToken cancellationToken = default) =>
        inner.MarkInstanceAsync(applicationId, instanceId, currentStep, state, cancelledBy, finishedAt,
            cancellationToken);

    public Task<IReadOnlyList<InstanceActionResult>> CancelInstancesAsync(Guid applicationId, Guid actorId,
        IReadOnlyList<string> instanceIds, string reason, CancellationToken cancellationToken = default) =>
        inner.CancelInstancesAsync(applicationId, actorId, instanceIds, reason, cancellationToken);

    public Task<IReadOnlyList<InstanceActionResult>> RestartInstancesAsync(Guid applicationId, Guid actorId,
        IReadOnlyList<string> instanceIds, string reason, string idempotencyKey,
        CancellationToken cancellationToken = default) =>
        inner.RestartInstancesAsync(applicationId, actorId, instanceIds, reason, idempotencyKey,
            cancellationToken);

    public Task<InstanceActionOutcome> WithdrawAsync(Guid applicationId, Guid actorId, string entity,
        Guid recordId, string reason, CancellationToken cancellationToken = default) =>
        inner.WithdrawAsync(applicationId, actorId, entity, recordId, reason, cancellationToken);
}
