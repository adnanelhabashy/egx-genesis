using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Observability;
using EgxGenesis.Persistence;
using EgxGenesis.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public class TelemetryTests(TelemetryHost host) : IClassFixture<TelemetryHost>
{
    [Fact]
    public async Task Request_and_resume_share_one_trace()
    {
        host.Spans.Clear();
        using var response = await host.Client.GetAsync("/healthz");
        response.EnsureSuccessStatusCode();
        var request = Assert.Single(host.Spans, span => span.Kind == ActivityKind.Server);
        await host.EnqueueResumeAsync(request.Id);
        await host.ResumeOnceAsync();
        Assert.Contains(host.Spans, span =>
            span.TraceId == request.TraceId && span.ParentSpanId == request.SpanId);
    }

    [Fact]
    public async Task Metrics_present()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name == PlatformMetrics.MeterName)
                names.Add(instrument.Name);
        };
        listener.Start();

        using var response = await host.Client.GetAsync("/healthz");
        response.EnsureSuccessStatusCode();

        foreach (var metric in new[]
        {
            "egx.outbox.backlog",
            "egx.outbox.oldest_age_seconds",
            "egx.resume.failures",
            "egx.host.refresh_failures",
            "egx.audit.chain_breaks",
            "egx.audit.forward_lag_seconds",
        })
            Assert.Contains(metric, names);

        // #95 and #87 are still open: those metric groups belong to their issues.
        Assert.DoesNotContain("egx.incident.open", names);
        Assert.DoesNotContain("egx.incident.oldest_age_seconds", names);
        Assert.DoesNotContain("egx.idempotency.conflicts", names);
    }

    [Fact]
    public async Task Logs_carry_no_values()
    {
        host.Logs.Clear();
        host.Spans.Clear();
        const string recordValue = "Salary=ZZZ-TOP-SECRET";
        const string token = "secret-bearer-token-never-logged";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/csp-report")
        {
            Content = new StringContent(
                "{\"csp-report\":{\"document-uri\":\"https://egx.test/runtime?value=" + recordValue +
                "&access_token=" + token + "\",\"blocked-uri\":\"https://egx.test/app.js\"," +
                "\"violated-directive\":\"script-src 'self'\"}}",
                Encoding.UTF8, "application/csp-report"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // A Business Record write carrying the same value emits no log line with it.
        var applicationId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await SeedWriterAsync(applicationId, userId);
        var written = await host.Services.GetRequiredService<IRecords>().CreateAsync(
            applicationId, userId, [], "Disclosure", 1,
            "{\"amount\": 999999, \"reason\": \"" + recordValue + "\"}");
        Assert.Equal(RecordOutcome.Ok, written.Outcome);

        var text = host.Logs.AllText;
        Assert.DoesNotContain(recordValue, text);
        Assert.DoesNotContain(token, text);
        var server = Assert.Single(host.Spans, span => span.Kind == ActivityKind.Server);
        Assert.Contains(host.Logs.Entries, entry =>
            entry.ScopeValues.TryGetValue("TraceId", out var traceId)
            && Equals(traceId, server.TraceId.ToHexString())
            && entry.ScopeValues.TryGetValue("SpanId", out var spanId)
            && !string.IsNullOrEmpty(spanId?.ToString()));
    }

    [Fact]
    public async Task Collector_down_still_serves()
    {
        // The OTLP endpoint is configured but refused: a host must still start and serve.
        using var factory = host.CreateFactoryWithEndpoint("http://127.0.0.1:9");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Chain_break_metric()
    {
        await using var throwaway = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(throwaway.DeployConnectionString);
        var adminConnection = throwaway.AdminConnectionString;
        var readerConnection = WithRole(throwaway, "egx_audit_reader", "egx-audit-reader-dev-only");
        await using (var admin = new Npgsql.NpgsqlConnection(adminConnection))
        {
            await admin.OpenAsync();
            await using (var seed = new Npgsql.NpgsqlCommand(
                """
                INSERT INTO audit.audit_records (event_type, actor, details)
                VALUES ('login', 'actor-1', '{}'::jsonb), ('logout', 'actor-1', '{}'::jsonb)
                """, admin))
                await seed.ExecuteNonQueryAsync();
            await using (var replica = new Npgsql.NpgsqlCommand(
                "SET session_replication_role = replica", admin))
                await replica.ExecuteNonQueryAsync();
            try
            {
                await using var tamper = new Npgsql.NpgsqlCommand(
                    "UPDATE audit.audit_records SET actor = 'mallory' WHERE event_type = 'login'", admin);
                Assert.Equal(1, await tamper.ExecuteNonQueryAsync());
            }
            finally
            {
                await using var origin = new Npgsql.NpgsqlCommand(
                    "SET session_replication_role = origin", admin);
                await origin.ExecuteNonQueryAsync();
            }
        }

        Assert.NotEmpty(await AuditChainVerifier.VerifyAsync(readerConnection));
        var forwardPath = Path.Combine(Path.GetTempPath(), $"egx-telemetry-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Audit:ReaderConnectionString"] = readerConnection,
                    ["Audit:ForwardPath"] = forwardPath,
                })
                .Build();
            var jobs = new AuditJobs(NullLogger<AuditJobs>.Instance, configuration);

            var breaks = 0L;
            var lag = -1d;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == PlatformMetrics.MeterName
                    && instrument.Name is "egx.audit.chain_breaks" or "egx.audit.forward_lag_seconds")
                    meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                if (instrument.Name == "egx.audit.chain_breaks")
                    Interlocked.Add(ref breaks, value);
            });
            listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (instrument.Name == "egx.audit.forward_lag_seconds")
                    lag = value;
            });
            listener.Start();

            await jobs.RunOnceAsync(readerConnection, forwardPath, default);
            listener.RecordObservableInstruments();
            Assert.Equal(1, breaks);

            // The lag is read from the last forwarded record's occurred_at.
            var lines = await File.ReadAllLinesAsync(forwardPath);
            Assert.NotEmpty(lines);
            var node = JsonNode.Parse(lines[^1])!.AsObject();
            node["OccurredAt"] = DateTimeOffset.UtcNow.AddMinutes(-5);
            await File.WriteAllLinesAsync(forwardPath, lines[..^1].Append(node.ToJsonString()));
            await jobs.RunOnceAsync(readerConnection, forwardPath, default);
            listener.RecordObservableInstruments();
            Assert.True(lag > 200, $"Expected forwarding lag above 200 seconds, got {lag}.");
        }
        finally
        {
            File.Delete(forwardPath);
        }
    }

    [Fact]
    public async Task No_personal_data_in_logs()
    {
        const string email = "person@example.com";
        const string ip = "203.0.113.77";
        const string token = "bearer-secret-token";
        var applicationId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        host.Logs.Clear();
        host.Spans.Clear();

        using (var request = new HttpRequestMessage(HttpMethod.Get, "/healthz"))
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
            request.Headers.TryAddWithoutValidation("X-Test-Email", email);
            using var response = await host.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        // A module call adds the Application scope's uuid to every log entry inside it; a
        // caller passing a name in ApplicationId is filtered out, never logged.
        var logger = host.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
            .CreateLogger("TelemetryTests.Scope");
        await ApplicationScope.RunAsync(host.ConnectionStringFor("workflows"), applicationId, userId,
            PartnerScope.Internal, conn =>
            {
                using (logger.BeginScope(new Dictionary<string, object?>
                       {
                           ["ApplicationId"] = "Human Resources Application",
                       }))
                {
                    logger.LogInformation("Scoped module operation completed.");
                }
                return Task.FromResult(0);
            });

        var text = host.Logs.AllText;
        Assert.DoesNotContain(email, text);
        Assert.DoesNotContain(ip, text);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotContain(userId.ToString(), text);
        Assert.DoesNotContain("Human Resources Application", text);

        var scoped = Assert.Single(host.Logs.Entries, entry =>
            entry.Message.Contains("Scoped module operation completed.", StringComparison.Ordinal));
        Assert.Equal(applicationId.ToString("D"), scoped.ScopeValues["ApplicationId"]?.ToString());

        // Traces never carry the personal data or token either.
        foreach (var span in host.Spans)
            foreach (var tag in span.Tags)
            {
                var value = tag.Value?.ToString() ?? "";
                Assert.DoesNotContain(email, value);
                Assert.DoesNotContain(ip, value);
                Assert.DoesNotContain(token, value);
            }
        Assert.All(host.Logs.Entries, entry => Assert.DoesNotContain(userId.ToString(), entry.Message));
    }

    private async Task SeedWriterAsync(Guid applicationId, Guid userId)
    {
        await using var connection = new NpgsqlConnection(host.AdminConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection,
            "INSERT INTO applications.applications (id, slug, name, active_release) VALUES (@app, @slug, 'Telemetry Log', 1)",
            ("app", applicationId), ("slug", $"telemetry-log-{applicationId:N}"[..24]));
        await ExecuteAsync(connection,
            """
            INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
            VALUES (@app, 'Disclosure', 1,
                    '{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string"}]}'::jsonb, @user)
            """,
            ("app", applicationId), ("user", userId));
        await ExecuteAsync(connection,
            "INSERT INTO access.application_memberships (application_id, user_id) VALUES (@app, @user)",
            ("app", applicationId), ("user", userId));
        await ExecuteAsync(connection,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES (@app, 'clerk')",
            ("app", applicationId));
        await ExecuteAsync(connection,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES (@app, 'clerk', 'create', 'Disclosure', ''),
                   (@app, 'clerk', 'read', 'Disclosure', ''),
                   (@app, 'clerk', 'write', 'Disclosure', 'amount'),
                   (@app, 'clerk', 'write', 'Disclosure', 'reason')
            """,
            ("app", applicationId));
        await ExecuteAsync(connection,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES (@app, 'clerk', 'user', @user::text)
            """,
            ("app", applicationId), ("user", userId));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static string WithRole(ThrowawayDatabase database, string role, string password)
    {
        var databaseName = new Npgsql.NpgsqlConnectionStringBuilder(database.AdminConnectionString).Database;
        return new Npgsql.NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString)
        {
            Username = role,
            Password = password,
            Database = databaseName,
        }.ConnectionString;
    }
}
