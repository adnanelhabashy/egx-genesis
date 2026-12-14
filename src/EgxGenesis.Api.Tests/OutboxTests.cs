using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>#82 / ADR-0037: the outbox delivers an in-app row and one plain-text email per
/// action, exactly once per dedup key, with retries and stale-claim recovery. The worker runs
/// on the audit role with no Application scope; every test keeps its data unique.</summary>
[Collection("Postgres")]
public sealed class OutboxTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("82100000-0000-0000-0000-000000000001");
    private static readonly Guid User = Guid.Parse("82100000-0000-0000-0000-0000000000a1");
    private static readonly Guid Reviewer = Guid.Parse("82100000-0000-0000-0000-0000000000a2");

    [Fact]
    public async Task Dedup_key_delivers_once()
    {
        await db.ResetDataAsync();
        await using var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal);
        var outbox = new Outbox();
        var payload = new { userId = User, applicationName = "Expenses", link = "/tasks/1", language = "en" };
        await outbox.Enqueue("task.assigned", payload, "task:1");
        await outbox.Enqueue("task.assigned", payload, "task:1");
        await tx.Transaction.CommitAsync();

        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM audit.outbox_messages WHERE dedup_key = 'task:1'"));
    }

    [Fact]
    public async Task Caller_cannot_enqueue_for_another_application()
    {
        await db.ResetDataAsync();
        await using var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal);
        await using var crossApp = new NpgsqlCommand(
            """
            INSERT INTO audit.outbox_messages (application_id, kind, payload)
            VALUES ($1, 'task.assigned', '{}'::jsonb)
            """, tx.Connection, tx.Transaction);
        crossApp.Parameters.AddWithValue(Guid.NewGuid());

        var denied = await Assert.ThrowsAsync<PostgresException>(() => crossApp.ExecuteNonQueryAsync());
        Assert.Equal("42501", denied.SqlState);
        await tx.Transaction.RollbackAsync();
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.outbox_messages"));
    }

    [Fact]
    public async Task Module_role_cannot_read_the_outbox_with_the_worker_setting()
    {
        await db.ResetDataAsync();
        await EnqueueAsync(User, "task.assigned", Payload(User, "/tasks/secret"), "task:secret:assigned");

        // The runtime grant is INSERT only: a module role cannot read any outbox row.
        Assert.False(await db.AdminQuerySingleAsync<bool>(
            "SELECT has_table_privilege('egx_workflows', 'audit.outbox_messages', 'SELECT')"));

        // And the worker policy itself is granted to egx_audit only: even if a SELECT grant
        // appeared, declaring the worker scope without an Application reveals nothing.
        await db.AdminExecuteAsync("GRANT SELECT ON audit.outbox_messages TO egx_workflows");
        try
        {
            var visible = await ApplicationScope.RunAsync(
                SharedTablesFixture.ConnectionStringFor("workflows"), null, null, PartnerScope.Internal,
                async conn =>
                {
                    await using var setting = new NpgsqlCommand(
                        "SELECT set_config('app.outbox_worker', 'on', true)", conn);
                    await setting.ExecuteNonQueryAsync();
                    await using var count = new NpgsqlCommand(
                        "SELECT count(*) FROM audit.outbox_messages", conn);
                    return (long)(await count.ExecuteScalarAsync())!;
                });
            Assert.Equal(0L, visible);
        }
        finally
        {
            await db.AdminExecuteAsync("REVOKE SELECT ON audit.outbox_messages FROM egx_workflows");
        }
    }

    [Theory]
    [InlineData("task.assigned")]
    [InlineData("task.queued")]
    [InlineData("task.returned")]
    [InlineData("task.reminder")]
    [InlineData("incident.opened")]
    [InlineData("draft.review")]
    [InlineData("request.finished")]
    [InlineData("partner.invited")]
    public void Templates_have_no_business_content(string kind)
    {
        // The handler at the call site passes only these facts; extra keys are record data
        // and a secret, and neither language may render them (ADR-0037).
        var payload = new Dictionary<string, string>
        {
            ["applicationName"] = "Expenses",
            ["link"] = "/tasks/1",
            ["language"] = "en",
            ["escalated"] = "true",
            ["outcome"] = "returned",
            ["recordValue"] = "Salary=999999",
            ["secret"] = "relay-secret-value",
            ["email"] = "leak@example.com",
        };

        foreach (var language in new[] { "ar", "en" })
        {
            var text = NotificationTemplates.Render(kind, language, payload);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("999999", text);
            Assert.DoesNotContain("relay-secret-value", text);
            Assert.DoesNotContain("leak@example.com", text);
            Assert.DoesNotContain("/tasks/1", text);
            var arabic = text.Any(character => character is >= '\u0600' and <= '\u06ff');
            Assert.Equal(language == "ar", arabic);
        }
    }

    [Fact]
    public async Task Failure_retries_email_only()
    {
        await db.ResetDataAsync();
        var taskId = Guid.NewGuid();
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            // The caller's own row commits with the outbox row: a later email retry must not
            // replay either of them.
            await using (var task = new NpgsqlCommand(
                "INSERT INTO workflows.human_tasks (id, application_id, name) VALUES ($1, $2, 'Review')",
                tx.Connection, tx.Transaction))
            {
                task.Parameters.AddWithValue(taskId);
                task.Parameters.AddWithValue(App);
                await task.ExecuteNonQueryAsync();
            }
            await new Outbox().Enqueue("task.assigned", Payload(User, "/tasks/1"), $"task:{taskId}:assigned");
            await tx.Transaction.CommitAsync();
        }

        var sender = new FakeRelaySender { Failure = new InvalidOperationException("relay down") };
        using var helper = new WorkerHelper(sender, DefaultDirectory());
        var worker = helper.Worker;
        Assert.Equal(1, await worker.RunOnceAsync(default));

        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            "SELECT state || ':' || attempts FROM audit.outbox_messages"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));
        Assert.Empty(sender.Emails);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_tasks WHERE id = '{taskId}'"));

        // The backoff (min(300, 2^attempts) seconds) has elapsed; the retry sends once and
        // leaves the caller's rows exactly as they were.
        await db.AdminExecuteAsync(
            "UPDATE audit.outbox_messages SET claimed_at = now() - interval '1 hour'");
        sender.Failure = null;
        Assert.Equal(1, await worker.RunOnceAsync(default));

        Assert.Equal("Sent:1", await db.AdminQuerySingleAsync<string>(
            "SELECT state || ':' || attempts FROM audit.outbox_messages"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));
        Assert.Single(sender.Emails);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_tasks WHERE id = '{taskId}'"));
    }

    [Fact]
    public async Task No_relay_still_delivers_in_app()
    {
        await db.ResetDataAsync();
        await EnqueueAsync(User, "task.assigned", Payload(User, "/tasks/no-relay"), "task:no-relay:assigned");

        var sender = new FakeRelaySender();
        using var helper = new WorkerHelper(sender, DefaultDirectory(), new Dictionary<string, string?>
        {
            ["Outbox:RelayHost"] = null,
        });

        // Not RunOnceAsync: the background loop itself must run with no relay configured.
        await helper.Worker.StartAsync(default);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline
                   && await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications") == 0)
                await Task.Delay(20);
        }
        finally
        {
            await helper.Worker.StopAsync(default);
        }

        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));
        Assert.Equal("Sent", await db.AdminQuerySingleAsync<string>("SELECT state FROM audit.outbox_messages"));
        Assert.Empty(sender.Emails);
    }

    [Fact]
    public async Task User_without_directory_email_still_gets_in_app()
    {
        await db.ResetDataAsync();
        await EnqueueAsync(User, "task.assigned", Payload(User, "/tasks/no-email"), "task:no-email:assigned");

        var sender = new FakeRelaySender();
        using var helper = new WorkerHelper(sender, new FakeDirectory(new Dictionary<Guid, string>()));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));
        Assert.Equal("Sent", await db.AdminQuerySingleAsync<string>("SELECT state FROM audit.outbox_messages"));
        Assert.Empty(sender.Emails);
    }

    [Fact]
    [Trait("Suite", "All")]
    public async Task Two_hosts_deliver_once()
    {
        await db.ResetDataAsync();
        for (var index = 0; index < 12; index++)
            await EnqueueAsync(User, "task.assigned", Payload(User, $"/tasks/{index}"), $"task:{index}:assigned");

        var sender = new FakeRelaySender { Delay = TimeSpan.FromMilliseconds(20) };
        var directory = new FakeDirectory(new Dictionary<Guid, string> { [User] = "user@egx.test" });
        using var first = new WorkerHelper(sender, directory);
        using var second = new WorkerHelper(sender, directory);

        await Task.WhenAll(first.Worker.RunOnceAsync(default), second.Worker.RunOnceAsync(default));

        Assert.Equal(12, sender.Emails.Count);
        Assert.Equal(12, sender.Emails.Select(email => email.Body).Distinct().Count());
        Assert.Equal(12L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));
        Assert.Equal(12L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM audit.outbox_messages WHERE state = 'Sent'"));
    }

    [Fact]
    public async Task Stale_claim_reclaimed()
    {
        await db.ResetDataAsync();
        var sender = new FakeRelaySender();
        using var helper = new WorkerHelper(sender, DefaultDirectory());
        var worker = helper.Worker;

        await EnqueueAsync(User, "task.assigned", Payload(User, "/tasks/stale"), "task:stale:assigned");
        await db.AdminExecuteAsync(
            "UPDATE audit.outbox_messages SET state = 'Claimed', claimed_at = now() - interval '1 hour'");
        Assert.Equal(1, await worker.RunOnceAsync(default));

        Assert.Single(sender.Emails);
        Assert.Equal("Sent", await db.AdminQuerySingleAsync<string>("SELECT state FROM audit.outbox_messages"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM audit.notifications"));

        // A fresh claim belongs to another live host and must not be stolen.
        await EnqueueAsync(User, "task.assigned", Payload(User, "/tasks/fresh"), "task:fresh:assigned");
        await db.AdminExecuteAsync(
            $"UPDATE audit.outbox_messages SET state = 'Claimed', claimed_at = now() WHERE dedup_key = 'task:fresh:assigned'");
        Assert.Equal(0, await worker.RunOnceAsync(default));
        Assert.Single(sender.Emails);
        Assert.Equal("Claimed", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE dedup_key = 'task:fresh:assigned'"));
    }

    [Fact]
    public async Task No_secrets_in_payload()
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $$"""
             INSERT INTO applications.applications (id, slug, name)
             VALUES ('{{applicationId}}', 'secrets-{{applicationId:N}}', 'Expenses');
             INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
             VALUES ('{{applicationId}}', '{{Reviewer}}', false, true),
                    ('{{applicationId}}', '{{User}}', true, false);
             INSERT INTO records.business_records (id, application_id, entity, data)
             VALUES (gen_random_uuid(), '{{applicationId}}', 'Disclosure', '{"salary":"Salary=999999"}'::jsonb);
             """);

        using var services = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"))
            .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
            .AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"))
            .BuildServiceProvider();
        await services.GetRequiredService<IApplications>()
            .SubmitAsync(applicationId, User);

        var payload = await db.AdminQuerySingleAsync<string>(
            "SELECT payload::text FROM audit.outbox_messages WHERE kind = 'draft.review'");
        using var document = JsonDocument.Parse(payload);
        Assert.Equal(
            new[] { "applicationName", "language", "link", "outcome", "userId" }.Order(),
            document.RootElement.EnumerateObject().Select(property => property.Name).Order());
        Assert.Equal(Reviewer.ToString(), document.RootElement.GetProperty("userId").GetString());
        Assert.DoesNotContain("relay-secret", payload);
        Assert.DoesNotContain("999999", payload);
        Assert.DoesNotContain("@", payload);

        var sender = new FakeRelaySender();
        var directory = new FakeDirectory(new Dictionary<Guid, string> { [Reviewer] = "reviewer@egx.test" });
        var logs = new ListLogger<OutboxWorker>();
        using var helper = new WorkerHelper(sender, directory, new Dictionary<string, string?>
        {
            ["Secrets:relay-password"] = "relay-secret-value",
            ["Outbox:RelayPasswordSecret"] = "relay-password",
        }, logs);
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        var email = Assert.Single(sender.Emails);
        Assert.Equal("reviewer@egx.test", email.To);
        Assert.DoesNotContain("relay-secret-value", email.Subject + email.Body);
        Assert.DoesNotContain("999999", email.Body);
        var log = string.Join("\n", logs.Messages);
        Assert.DoesNotContain("relay-secret-value", log);
        Assert.DoesNotContain("999999", log);
        Assert.DoesNotContain("reviewer@egx.test", log);
    }

    [Fact]
    public async Task Request_finished_goes_to_requester()
    {
        await db.ResetDataAsync();
        var recordId = Guid.NewGuid();
        await EnqueueAsync(User, NotificationTemplates.RequestFinished,
            new
            {
                userId = User,
                applicationName = "Expenses",
                link = $"/requests/{recordId}",
                language = "en",
            },
            $"request:{recordId}:finished");

        var sender = new FakeRelaySender();
        var directory = new FakeDirectory(new Dictionary<Guid, string> { [User] = "requester@egx.test" });
        // The recipient's stored UI language wins over the payload's fallback (bilingual emails).
        using var helper = new WorkerHelper(sender, directory, preferences: new FakePreferences("ar"));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        var email = Assert.Single(sender.Emails);
        Assert.Equal("requester@egx.test", email.To);
        Assert.Contains("اكتمل طلبك", email.Subject);
        Assert.Contains("اكتمل طلبك", email.Body);
        Assert.Equal(User.ToString(), await db.AdminQuerySingleAsync<string>(
            "SELECT user_id::text FROM audit.notifications"));
        Assert.Equal(NotificationTemplates.RequestFinished, await db.AdminQuerySingleAsync<string>(
            "SELECT kind FROM audit.notifications"));
        Assert.Equal($"/requests/{recordId}", await db.AdminQuerySingleAsync<string>(
            "SELECT link FROM audit.notifications"));
        Assert.Equal(NotificationTemplates.Render(NotificationTemplates.RequestFinished, "en",
            new Dictionary<string, string> { ["applicationName"] = "Expenses" }), await db.AdminQuerySingleAsync<string>(
            "SELECT message_en FROM audit.notifications"));
        Assert.Equal(NotificationTemplates.Render(NotificationTemplates.RequestFinished, "ar",
            new Dictionary<string, string> { ["applicationName"] = "Expenses" }), await db.AdminQuerySingleAsync<string>(
            "SELECT message_ar FROM audit.notifications"));
    }

    [Fact]
    public async Task Open_task_notifies_the_assignee_and_every_queue_holder()
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        var assignee = Guid.NewGuid();
        var firstHolder = Guid.NewGuid();
        var secondHolder = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $$"""
             INSERT INTO access.application_memberships (application_id, user_id)
             VALUES ('{{applicationId}}', '{{assignee}}'),
                    ('{{applicationId}}', '{{firstHolder}}'),
                    ('{{applicationId}}', '{{secondHolder}}');
             INSERT INTO access.application_roles (application_id, role_name)
             VALUES ('{{applicationId}}', 'reviewers');
             INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
             VALUES ('{{applicationId}}', 'reviewers', 'user', '{{firstHolder}}'),
                    ('{{applicationId}}', 'reviewers', 'user', '{{secondHolder}}');
             """);

        using var services = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
            .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
            .BuildServiceProvider();
        var workflows = services.GetRequiredService<IWorkflows>();
        var recordId = Guid.NewGuid();
        var named = await workflows.OpenTask(applicationId, assignee, null, "user", "Review disclosure",
            "instance-assigned", "activity-1", "execution-1", "review", 1, recordId,
            [HumanTaskOutcomes.Accept]);
        var queued = await workflows.OpenTask(applicationId, null, "reviewers", "role", "Review queue",
            "instance-queued", "activity-2", "execution-2", "review", 1, recordId,
            [HumanTaskOutcomes.Accept]);

        Assert.Equal($"task:{named}:assigned", await db.AdminQuerySingleAsync<string>(
            "SELECT dedup_key FROM audit.outbox_messages WHERE kind = 'task.assigned'"));
        Assert.Equal(assignee.ToString(), await db.AdminQuerySingleAsync<string>(
            "SELECT payload->>'userId' FROM audit.outbox_messages WHERE kind = 'task.assigned'"));
        Assert.Equal(
            new[] { $"task:{queued}:queued:{firstHolder}", $"task:{queued}:queued:{secondHolder}" }.Order(),
            (await db.AdminQueryAsync(
                "SELECT dedup_key FROM audit.outbox_messages WHERE kind = 'task.queued'",
                reader => reader.GetString(0))).Order());
    }

    [Fact]
    public async Task Open_task_with_applications_registered_names_the_application()
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $$"""
             INSERT INTO applications.applications (id, slug, name)
             VALUES ('{{applicationId}}', 'named-{{applicationId.ToString("N")}}', 'Expenses')
             """);
        using var services = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"))
            .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
            .AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"))
            .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
            .BuildServiceProvider();
        var taskId = await services.GetRequiredService<IWorkflows>().OpenTask(applicationId, User, null, "user",
            "Review disclosure", "instance-name", "activity-1", "execution-1", "review", 1, Guid.NewGuid(),
            [HumanTaskOutcomes.Accept]);

        Assert.Equal("Expenses", await db.AdminQuerySingleAsync<string>(
            $$"""
             SELECT payload->>'applicationName' FROM audit.outbox_messages
             WHERE dedup_key = 'task:{{taskId}}:assigned'
             """));
    }

    [Fact]
    public async Task Task_assigned_notification_goes_to_the_delegate()
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        var delegateId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $$"""
             INSERT INTO access.application_memberships (application_id, user_id)
             VALUES ('{{applicationId}}', '{{User}}'), ('{{applicationId}}', '{{delegateId}}');
             INSERT INTO access.application_roles (application_id, role_name)
             VALUES ('{{applicationId}}', 'examiner');
             INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
             VALUES ('{{applicationId}}', 'examiner', 'user', '{{User}}'),
                    ('{{applicationId}}', 'examiner', 'user', '{{delegateId}}');
             INSERT INTO access.delegations
                 (id, application_id, delegator_id, delegate_id, role_name, from_date, to_date)
             VALUES (gen_random_uuid(), '{{applicationId}}', '{{User}}', '{{delegateId}}',
                     'examiner', '2026-01-05', '2026-01-09');
             """);

        using var services = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
            .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
            .AddSingleton<TimeProvider>(new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 7, 12, 0, 0, TimeSpan.Zero)))
            .BuildServiceProvider();
        var taskId = await services.GetRequiredService<IWorkflows>().OpenTask(applicationId, User, null, "user",
            "Review disclosure", "instance-delegated", "activity-1", "execution-1", "review", 1,
            Guid.NewGuid(), [HumanTaskOutcomes.Accept]);

        Assert.Equal(delegateId, await db.AdminQuerySingleAsync<Guid>(
            $"SELECT assignee_id FROM workflows.human_tasks WHERE id = '{taskId}'"));
        Assert.Equal(delegateId.ToString(), await db.AdminQuerySingleAsync<string>(
            $"SELECT payload->>'userId' FROM audit.outbox_messages WHERE dedup_key = 'task:{taskId}:assigned'"));
    }

    [Fact]
    public async Task Review_submit_enqueues_notification()
    {
        var applicationId = await SeedReviewApplicationAsync();
        using var services = ReviewServices();
        await services.GetRequiredService<IApplications>().SubmitAsync(applicationId, User);

        Assert.Equal("draft.review", await db.AdminQuerySingleAsync<string>("SELECT kind FROM audit.outbox_messages"));
        Assert.Equal(Reviewer.ToString(), await db.AdminQuerySingleAsync<string>(
            "SELECT payload->>'userId' FROM audit.outbox_messages"));
        Assert.Equal("submitted", await db.AdminQuerySingleAsync<string>(
            "SELECT payload->>'outcome' FROM audit.outbox_messages"));
        Assert.Equal($"draft:{applicationId}:0:submitted:{Reviewer}", await db.AdminQuerySingleAsync<string>(
            "SELECT dedup_key FROM audit.outbox_messages"));
    }

    [Fact]
    public async Task Review_return_notifies_the_creator()
    {
        var applicationId = await SeedReviewApplicationAsync();
        using var services = ReviewServices();
        var applications = services.GetRequiredService<IApplications>();
        await applications.SubmitAsync(applicationId, User);

        await applications.ReturnAsync(applicationId, Reviewer, DefinitionKind.Form, "main", "Fix the label");

        Assert.Equal("returned", await db.AdminQuerySingleAsync<string>(
            $$"""
             SELECT payload->>'outcome' FROM audit.outbox_messages
             WHERE kind = 'draft.review' AND payload->>'userId' = '{{User}}'
             """));
        Assert.Equal($"draft:{applicationId}:0:returned:{User}", await db.AdminQuerySingleAsync<string>(
            $$"""
             SELECT dedup_key FROM audit.outbox_messages
             WHERE kind = 'draft.review' AND payload->>'userId' = '{{User}}'
             """));
    }

    private async Task<Guid> SeedReviewApplicationAsync()
    {
        await db.ResetDataAsync();
        var applicationId = Guid.NewGuid();
        await db.AdminExecuteAsync(
            $$"""
             INSERT INTO applications.applications (id, slug, name)
             VALUES ('{{applicationId}}', 'review-{{applicationId.ToString("N")}}', 'Expenses');
             INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
             VALUES ('{{applicationId}}', '{{Reviewer}}', false, true),
                    ('{{applicationId}}', '{{User}}', true, false);
             """);
        return applicationId;
    }

    private static ServiceProvider ReviewServices() => new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"))
        .AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"))
        .AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"))
        .BuildServiceProvider();

    private static object Payload(Guid userId, string link) =>
        new { userId, applicationName = "Expenses", link, language = "en" };

    private async Task EnqueueAsync(Guid userId, string kind, object payload, string dedupKey)
    {
        await using var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, userId,
            PartnerScope.Internal);
        await new Outbox().Enqueue(kind, payload, dedupKey);
        await tx.Transaction.CommitAsync();
    }

    private static FakeDirectory DefaultDirectory() =>
        new(new Dictionary<Guid, string> { [User] = "user@egx.test", [Reviewer] = "reviewer@egx.test" });

    private sealed class WorkerHelper : IDisposable
    {
        private readonly ServiceProvider provider;

        public WorkerHelper(FakeRelaySender sender, IDirectory directory,
            IReadOnlyDictionary<string, string?>? overrides = null, ILogger<OutboxWorker>? logger = null,
            IUserPreferencesStore? preferences = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(directory);
            services.AddSingleton<IRelaySender>(sender);
            if (preferences is not null) services.AddSingleton(preferences);
            provider = services.BuildServiceProvider();
            var settings = new Dictionary<string, string?>
            {
                ["Audit:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("audit"),
                ["Outbox:RelayHost"] = "relay.egx.test",
                ["Outbox:BatchSize"] = "50",
                ["Outbox:StaleClaimSeconds"] = "300",
                ["Outbox:MaxAttempts"] = "5",
            };
            foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
                settings[key] = value;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            Worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(), configuration,
                logger ?? NullLogger<OutboxWorker>.Instance);
        }

        public OutboxWorker Worker { get; }

        public void Dispose() => provider.Dispose();
    }

    private sealed class FakePreferences(string? language) : IUserPreferencesStore
    {
        public Task<string?> GetLanguageAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(language);

        public Task SetLanguageAsync(Guid userId, string value,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add($"{formatter(state, exception)} {exception}");
    }

    private sealed class FakeRelaySender : IRelaySender
    {
        public List<RelayEmail> Emails { get; } = [];
        public Exception? Failure { get; set; }
        public TimeSpan Delay { get; set; }

        public async Task SendAsync(RelayEmail email, CancellationToken ct)
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Failure is not null) throw Failure;
            lock (Emails) Emails.Add(email);
        }
    }

    private sealed class FakeDirectory(IReadOnlyDictionary<Guid, string> emails) : IDirectory
    {
        public Task<Guid?> FindByDistinguishedNameAsync(string distinguishedName,
            CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);

        public Task<Guid?> FindByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(emails.ContainsKey(userId) ? userId : (Guid?)null);

        public Task<string?> FindEmailByIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(emails.GetValueOrDefault(userId));

        public Task<string?> FindManagerDistinguishedNameAsync(Guid userId,
            CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(string query, int take,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>([]);

        public Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(string query, int take,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DirectoryGroup>>([]);
    }
}
