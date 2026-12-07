using System.Threading.Channels;
using System.Transactions;
using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes;

internal sealed class ElsaCompletionSpike
{
    private readonly string databaseName = $"egx_p1_{Guid.NewGuid():N}";
    private readonly Guid applicationId = Guid.NewGuid();
    private string connection = null!;
    private bool databaseCreated;
    private IHost? host;
    private AsyncServiceScope? scope;

    public Channel<ActivityObservation> Activities { get; } = Channel.CreateUnbounded<ActivityObservation>();
    public Task AllowActivityToFinish { get; set; } = Task.CompletedTask;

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
            create table human_tasks (
                application_id uuid not null,
                id uuid not null,
                workflow_instance_id text not null,
                bookmark_id text not null,
                state text not null default 'Pending',
                primary key (application_id, id)
            );
            create table resume_outbox (
                application_id uuid not null,
                human_task_id uuid not null,
                outcome text not null,
                state text not null default 'Pending',
                failed_attempts integer not null default 0,
                primary key (application_id, human_task_id),
                foreign key (application_id, human_task_id) references human_tasks (application_id, id)
            );
            """);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(this);
        builder.Services.AddElsa(elsa => elsa
            .UseWorkflowManagement(management => management.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection)))
            .UseWorkflowRuntime(runtime =>
            {
                runtime.DistributedLockingOptions = options => options.LockAcquisitionTimeout = TimeSpan.FromSeconds(1);
                runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
            })
            .AddWorkflow<CompletionWorkflow>()
            .AddActivity<WaitForHumanTask>()
            .AddActivity<ObserveCompletion>());
        host = builder.Build();
        await host.StartAsync();
        scope = host.Services.CreateAsyncScope();
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (scope is { } services)
                await services.DisposeAsync();
            if (host != null)
            {
                using (host)
                    await host.StopAsync();
            }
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

    public T Resolve<T>() where T : notnull => scope!.Value.ServiceProvider.GetRequiredService<T>();

    public async Task<HumanTaskResume> StartHumanTaskAsync()
    {
        var humanTaskId = Guid.NewGuid();
        var client = await Resolve<IWorkflowRuntime>().CreateClientAsync();
        var result = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(nameof(CompletionWorkflow), VersionOptions.Published),
            CorrelationId = humanTaskId.ToString()
        });
        var bookmark = Assert.Single(await Resolve<IBookmarkStore>().FindManyAsync(
            new BookmarkFilter { WorkflowInstanceId = result.WorkflowInstanceId }));
        var task = new HumanTaskResume(humanTaskId, result.WorkflowInstanceId, bookmark.Id);
        await ExecuteAsync("""
            insert into human_tasks (application_id, id, workflow_instance_id, bookmark_id)
            values (@application, @task, @instance, @bookmark)
            """, task.Id, ("instance", task.WorkflowInstanceId), ("bookmark", task.BookmarkId));
        return task;
    }

    public Task CompleteHumanTaskAsync(HumanTaskResume task, string outcome = "Approve") =>
        ExecuteAsync("""
            with completed as (
                update human_tasks set state = 'Completed'
                where application_id = @application and id = @task and state = 'Pending'
                returning application_id, id
            )
            insert into resume_outbox (application_id, human_task_id, outcome)
            select application_id, id, @outcome from completed
            """, task.Id, ("outcome", outcome));

    public async Task ResumeAsync(HumanTaskResume task, string outcome = "Approve")
    {
        await using var workerScope = host!.Services.CreateAsyncScope();
        var resumer = workerScope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
        await resumer.ResumeAsync(task.BookmarkId, new Dictionary<string, object> { ["Outcome"] = outcome });
    }

    public async Task<bool> HasBookmarkAsync(HumanTaskResume task) =>
        (await Resolve<IBookmarkStore>().FindManyAsync(new BookmarkFilter
        {
            BookmarkId = task.BookmarkId, WorkflowInstanceId = task.WorkflowInstanceId
        })).Any();

    public async Task<bool> HasFinishedWorkflowAsync(HumanTaskResume task)
    {
        var instance = await Resolve<IWorkflowInstanceStore>().FindAsync(
            new WorkflowInstanceFilter { Id = task.WorkflowInstanceId, CorrelationId = task.Id.ToString() });
        return instance?.SubStatus == WorkflowSubStatus.Finished;
    }

    public async Task WaitForFinishedWorkflowAsync(HumanTaskResume task, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!await HasFinishedWorkflowAsync(task))
            await Task.Delay(50, deadline.Token);
    }

    public Task<(string State, string? OutboxState)> ReadHumanTaskAsync(HumanTaskResume task) =>
        ReadHumanTaskAsync(task.Id);

    private async Task<(string State, string? OutboxState)> ReadHumanTaskAsync(Guid taskId)
    {
        await using var database = await OpenAsync(connection);
        await using var command = Command(database, """
            select task.state, outbox.state from human_tasks task
            left join resume_outbox outbox
              on outbox.application_id = task.application_id and outbox.human_task_id = task.id
            where task.application_id = @application and task.id = @task
            """, taskId);
        await using var rows = await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        return (rows.GetString(0), rows.IsDBNull(1) ? null : rows.GetString(1));
    }

    public async Task<IReadOnlyList<ResumeRequest>> ReadPendingResumesAsync()
    {
        await using var database = await OpenAsync(connection);
        await using var command = Command(database, """
            select task.id, task.workflow_instance_id, task.bookmark_id, outbox.outcome from resume_outbox outbox
            join human_tasks task
              on task.application_id = outbox.application_id and task.id = outbox.human_task_id
            where outbox.application_id = @application and outbox.state = 'Pending'
            order by outbox.human_task_id
            """);
        await using var rows = await command.ExecuteReaderAsync();
        var requests = new List<ResumeRequest>();
        while (await rows.ReadAsync())
            requests.Add(new(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2)), rows.GetString(3)));
        return requests;
    }

    public Task ReplaceBookmarkReferenceAsync(HumanTaskResume task, string missingBookmarkId) => ExecuteAsync("""
        update human_tasks set bookmark_id = @bookmark
        where application_id = @application and id = @task
        """, task.Id, ("bookmark", missingBookmarkId));

    public Task AcknowledgeAsync(HumanTaskResume task) => ExecuteAsync("""
        update resume_outbox set state = 'Delivered'
        where application_id = @application and human_task_id = @task and state = 'Pending'
        """, task.Id);

    public Task RecordUnresolvedResumeAsync(HumanTaskResume task) => ExecuteAsync("""
        update resume_outbox
        set failed_attempts = failed_attempts + 1,
            state = case when failed_attempts + 1 >= 3 then 'Incident' else 'Pending' end
        where application_id = @application and human_task_id = @task and state = 'Pending'
        """, task.Id);

    public async Task ObserveAsync(Guid taskId, string? outcome)
    {
        var hasAmbientTransaction = Transaction.Current != null;
        using var suppress = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        var (state, _) = await ReadHumanTaskAsync(taskId);
        suppress.Complete();

        await Activities.Writer.WriteAsync(new(taskId, hasAmbientTransaction, state, outcome));
        await AllowActivityToFinish;
    }

    private async Task ExecuteAsync(string sql, Guid? taskId = null, params (string Name, object Value)[] parameters)
    {
        await using var database = await OpenAsync(connection);
        await using var command = Command(database, sql, taskId);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private NpgsqlCommand Command(NpgsqlConnection database, string sql, Guid? taskId = null)
    {
        var command = new NpgsqlCommand(sql, database);
        command.Parameters.AddWithValue("application", applicationId);
        if (taskId is { } id)
            command.Parameters.AddWithValue("task", id);
        return command;
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var database = new NpgsqlConnection(connectionString);
        try
        {
            await database.OpenAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }
}

internal sealed record HumanTaskResume(Guid Id, string WorkflowInstanceId, string BookmarkId);

internal sealed record ResumeRequest(HumanTaskResume Task, string Outcome);

internal sealed record ActivityObservation(Guid HumanTaskId, bool HasAmbientTransaction, string HumanTaskState, string? Outcome);

public sealed class CompletionWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.DefinitionId = nameof(CompletionWorkflow);
        builder.Root = new Sequence { Activities = { new WaitForHumanTask(), new ObserveCompletion() } };
    }
}

public sealed class WaitForHumanTask : Activity
{
    protected override void Execute(ActivityExecutionContext context) =>
        context.CreateBookmark(context.WorkflowExecutionContext.CorrelationId!, includeActivityInstanceId: false);
}

public sealed class ObserveCompletion : CodeActivity
{
    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var spike = context.GetRequiredService<ElsaCompletionSpike>();
        var taskId = Guid.Parse(context.WorkflowExecutionContext.CorrelationId!);
        context.WorkflowInput.TryGetValue("Outcome", out var outcome);
        await spike.ObserveAsync(taskId, outcome as string);
    }
}
