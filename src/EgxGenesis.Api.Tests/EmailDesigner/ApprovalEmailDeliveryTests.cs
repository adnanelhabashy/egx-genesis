using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EgxGenesis.Api.Tests.EmailDesigner;
/// <summary>T11 (lead condition 1): the approval email renders through the Admin design (or
/// the default layout), the single-use URL travels sealed and reaches only the SMTP exchange,
/// and the acknowledge transaction wipes the rendered mail so nothing persists in clear text.</summary>
[Collection("Postgres")]
public sealed class ApprovalEmailDeliveryTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("82100000-0000-0000-0000-0000000000e9");
    private static readonly Guid User = Guid.Parse("82100000-0000-0000-0000-0000000000e1");
    private const string ApprovalUrl = "https://approve.egx.test/t/5ecret-token-9f2";

    [Fact]
    public async Task Approval_email_sends_once_and_is_wiped_after_delivery()
    {
        await db.ResetDataAsync();
        var configuration = BuildConfiguration();
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            await sender.SendApprovalEmailAsync(User, ApprovalUrl, "en");
            await tx.Transaction.CommitAsync();
        }

        var relay = new FakeRelaySender();
        using var helper = new WorkerHelper(relay, configuration,
            new FakeDirectory(new Dictionary<Guid, string> { [User] = "approver@egx.test" }));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));
        var deliveryState = await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM email.email_deliveries");
        Assert.True(deliveryState == "Sent",
            $"delivery is {deliveryState}; worker log: {string.Join(" || ", helper.Logs)}");

        var email = Assert.Single(relay.Emails);
        Assert.Equal("approver@egx.test", email.To);
        Assert.NotNull(email.HtmlBody);
        Assert.Equal(1, CountOccurrences(email.HtmlBody!, ApprovalUrl));
        Assert.Contains("Review and sign", email.HtmlBody);
        Assert.Contains(ApprovalUrl, email.Body);

        Assert.Equal("Sent", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM email.email_deliveries"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            """
            SELECT count(*) FROM email.email_deliveries
            WHERE state = 'Sent' AND html_cipher IS NULL AND text_cipher IS NULL
              AND url_cipher IS NULL AND images_cipher IS NULL
            """));
        Assert.Equal("Sent", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE kind = 'email.approval'"));
        Assert.Equal("/", await db.AdminQuerySingleAsync<string>(
            "SELECT link FROM audit.notifications WHERE kind = 'email.approval'"));

        // The URL appears nowhere persisted: not in the outbox payload, the notification row,
        // or the audit trail.
        var payloadLeaks = await db.AdminQueryAsync<long>(
            "SELECT count(*) FROM audit.outbox_messages WHERE payload::text LIKE '%' || $1 || '%'",
            reader => reader.GetInt64(0), ApprovalUrl);
        Assert.Equal(0L, Assert.Single(payloadLeaks));
        var auditLeaks = await db.AdminQueryAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE details::text LIKE '%' || $1 || '%'",
            reader => reader.GetInt64(0), ApprovalUrl);
        Assert.Equal(0L, Assert.Single(auditLeaks));
    }

    [Fact]
    public async Task No_relay_fails_the_message_and_keeps_the_sealed_delivery_for_reissue()
    {
        await db.ResetDataAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Audit:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("audit"),
                // No Outbox:RelayHost: the supported deploy default without a relay.
                ["Secrets:EmailDesigner:DeliveryKey"] = Convert.ToBase64String(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            })
            .Build();
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            await sender.SendApprovalEmailAsync(User, ApprovalUrl, "en");
            await tx.Transaction.CommitAsync();
        }

        var relay = new FakeRelaySender();
        using var helper = new WorkerHelper(relay, configuration,
            new FakeDirectory(new Dictionary<Guid, string> { [User] = "approver@egx.test" }));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        Assert.Empty(relay.Emails);
        // Terminal failure with a clear reason: the message is Failed, and the delivery stays
        // Pending and sealed so a reissue can recover it (T17).
        Assert.Equal("Failed", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE kind = 'email.approval'"));
        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            """
            SELECT state || ':' || (CASE WHEN url_cipher IS NULL THEN 0 ELSE 1 END)
            FROM email.email_deliveries
            """));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM audit.notifications WHERE kind = 'email.approval'"));
    }

    [Fact]
    public async Task Missing_directory_address_fails_message_and_cleans_sealed_delivery()
    {
        await db.ResetDataAsync();
        var configuration = BuildConfiguration();
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            await sender.SendApprovalEmailAsync(User, ApprovalUrl, "en");
            await tx.Transaction.CommitAsync();
        }

        var relay = new FakeRelaySender();
        using var helper = new WorkerHelper(relay, configuration,
            new FakeDirectory(new Dictionary<Guid, string>()));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        Assert.Empty(relay.Emails);
        Assert.Equal("Failed", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE kind = 'email.approval'"));
        Assert.Equal("Failed:0", await db.AdminQuerySingleAsync<string>(
            """
            SELECT state || ':' || (CASE WHEN url_cipher IS NULL THEN 0 ELSE 1 END)
            FROM email.email_deliveries
            """));
    }

    [Fact]
    public async Task Expired_delivery_is_failed_and_cleaned_without_sending()
    {
        await db.ResetDataAsync();
        var configuration = BuildConfiguration();
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            await sender.SendApprovalEmailAsync(User, ApprovalUrl, "en");
            await tx.Transaction.CommitAsync();
        }
        await ExecuteAsync(
            "UPDATE email.email_deliveries SET created_at = now() - interval '73 hours'");

        var relay = new FakeRelaySender();
        using var helper = new WorkerHelper(relay, configuration,
            new FakeDirectory(new Dictionary<Guid, string> { [User] = "approver@egx.test" }));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        Assert.Empty(relay.Emails);
        Assert.Equal("Failed", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE kind = 'email.approval'"));
        Assert.Equal("Failed:0", await db.AdminQuerySingleAsync<string>(
            """
            SELECT state || ':' || (CASE WHEN url_cipher IS NULL THEN 0 ELSE 1 END)
            FROM email.email_deliveries
            """));
    }

    [Fact]
    public async Task Withdrawn_link_is_revalidated_at_send_and_cleaned_without_sending()
    {
        await db.ResetDataAsync();
        var configuration = BuildConfiguration();
        var tokenId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO email.approval_tokens
                (id, application_id, human_task_id, approver_id, assignment_revision, token_hash,
                 record_id, field, attachment_id, source_sha256, document_id,
                 document_file_id, document_version_id, expires_at)
            VALUES ($1, $2, $3, $4, 1, $5, $6, 'document', $7, $8, 10, 11, 12,
                    now() + interval '1 hour')
            """,
            tokenId, App, Guid.NewGuid(), User, new string('a', 64), Guid.NewGuid(),
            Guid.NewGuid(), new string('b', 64));
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await using (var tx = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("workflows"), "egx_workflows", App, User,
            PartnerScope.Internal))
        {
            await sender.SendApprovalEmailAsync(User, ApprovalUrl, "en", default, tokenId);
            await tx.Transaction.CommitAsync();
        }
        // The link is withdrawn after the delivery is unsealed but before the send check.
        await ExecuteAsync(
            "UPDATE email.approval_tokens SET invalidated_at = now(), invalidation_reason = 'withdrawn' WHERE id = $1",
            tokenId);

        var relay = new FakeRelaySender();
        using var helper = new WorkerHelper(relay, configuration,
            new FakeDirectory(new Dictionary<Guid, string> { [User] = "approver@egx.test" }));
        Assert.Equal(1, await helper.Worker.RunOnceAsync(default));

        Assert.Empty(relay.Emails);
        Assert.Equal("Failed", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM audit.outbox_messages WHERE kind = 'email.approval'"));
        Assert.Equal("Failed:0", await db.AdminQuerySingleAsync<string>(
            """
            SELECT state || ':' || (CASE WHEN url_cipher IS NULL THEN 0 ELSE 1 END)
            FROM email.email_deliveries
            """));
        Assert.Contains(helper.Logs, line => line.Contains("no longer active"));
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) command.Parameters.AddWithValue(arg);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Send_rejects_non_https_urls_and_unknown_languages()
    {
        await db.ResetDataAsync();
        var configuration = BuildConfiguration();
        var sender = new ApprovalEmailSender(
            () => SharedTablesFixture.ConnectionStringFor("audit"),
            new Outbox(), new ConfigurationSecretStore(configuration), "EmailDesigner:DeliveryKey");
        await Assert.ThrowsAsync<ArgumentException>(
            () => sender.SendApprovalEmailAsync(User, "http://insecure.egx.test/t", "en"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => sender.SendApprovalEmailAsync(User, ApprovalUrl, "fr"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM email.email_deliveries"));
    }

    private static IConfiguration BuildConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:ConnectionString"] = SharedTablesFixture.ConnectionStringFor("audit"),
            ["Outbox:RelayHost"] = "relay.egx.test",
            ["Secrets:EmailDesigner:DeliveryKey"] = Convert.ToBase64String(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
        })
        .Build();

    private static int CountOccurrences(string haystack, string needle) =>
        needle.Length == 0 ? 0 : (haystack.Length - haystack.Replace(needle, "").Length) / needle.Length;

    private sealed class WorkerHelper : IDisposable
    {
        private readonly ServiceProvider provider;

        public WorkerHelper(FakeRelaySender sender, IConfiguration configuration, IDirectory directory)
        {
            var services = new ServiceCollection();
            services.AddSingleton(directory);
            services.AddSingleton<IRelaySender>(sender);
            provider = services.BuildServiceProvider();
            Logs = new List<string>();
            var logger = new CapturingLogger(Logs);
            Worker = new OutboxWorker(provider.GetRequiredService<IServiceScopeFactory>(),
                configuration, logger);
        }

        public OutboxWorker Worker { get; }

        public List<string> Logs { get; }

        public void Dispose() => provider.Dispose();
    }

    private sealed class CapturingLogger(List<string> logs) : Microsoft.Extensions.Logging.ILogger<OutboxWorker>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            logs.Add(formatter(state, exception) + (exception is null ? "" : $" | {exception.GetType().Name}: {exception.Message}"));
        }
    }

    private sealed class FakeRelaySender : IRelaySender
    {
        public List<RelayEmail> Emails { get; } = [];

        public Task SendAsync(RelayEmail email, CancellationToken ct)
        {
            Emails.Add(email);
            return Task.CompletedTask;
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
