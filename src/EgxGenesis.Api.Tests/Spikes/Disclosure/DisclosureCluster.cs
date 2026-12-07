using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Tests.Spikes.TwoHosts;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes.Disclosure;

// The issue #53 harness: one throwaway PostgreSQL database, two isolated worker
// processes ("host-a"/"host-b") with outbound internet blocked through a closed
// loopback proxy port. The tests drive the Disclosure slice over HTTP exactly as a
// browser (Forms path, X-Acting-User stands in for the BFF session) or an API client
// (Step Endpoints, Personal API Tokens) would.
public sealed class DisclosureCluster : IAsyncLifetime
{
    private readonly string databaseName = $"egx_p53_{Guid.NewGuid():N}";
    private readonly Guid applicationId = Guid.NewGuid();
    private readonly Dictionary<string, string> tokens = [];
    private string connection = null!;
    private bool databaseCreated;
    private SliceWorkerProcess? hostA;
    private SliceWorkerProcess? hostB;

    public string HostAName => "host-a";
    public string HostBName => "host-b";

    public SliceWorkerProcess HostA => hostA ?? throw new InvalidOperationException("Host A is stopped.");
    public SliceWorkerProcess HostB => hostB ?? throw new InvalidOperationException("Host B is stopped.");

    public string Token(string user) => tokens[user];

    public async Task InitializeAsync()
    {
        connection = new NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString)
        {
            Database = databaseName,
        }.ConnectionString;

        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"create database {databaseName}", admin);
            await create.ExecuteNonQueryAsync();
            databaseCreated = true;
        }

        await ExecuteAsync("""
            create table disclosures (
                application_id uuid not null,
                id uuid not null,
                workflow_instance_id text,
                state text not null,
                title text not null,
                amount_egp numeric(18,2) not null,
                created_by text not null,
                created_at timestamptz not null default now(),
                primary key (application_id, id)
            );
            create table disclosure_tasks (
                application_id uuid not null,
                disclosure_id uuid not null,
                step text not null,
                state text not null default 'Pending',
                completed_by text,
                completed_at timestamptz,
                primary key (application_id, disclosure_id, step)
            );
            create table resume_outbox (
                application_id uuid not null,
                disclosure_id uuid not null,
                step text not null,
                outcome text not null,
                state text not null default 'Pending',
                claimed_at timestamptz,
                failed_attempts integer not null default 0,
                primary key (application_id, disclosure_id, step)
            );
            create table form_submissions (
                application_id uuid not null,
                id bigint generated always as identity primary key,
                disclosure_id uuid not null,
                step text not null,
                payload jsonb not null,
                submitted_by text not null,
                submitted_at timestamptz not null default now()
            );
            create table application_membership (
                application_id uuid not null,
                username text not null,
                role text not null,
                primary key (application_id, username, role)
            );
            create table api_tokens (
                token_hash text primary key,
                username text not null,
                enabled boolean not null default true
            );
            create table step_idempotency (
                scope text not null,
                step text not null,
                caller text not null,
                idempotency_key text not null,
                fingerprint text not null,
                response_status int not null default 0,
                response_body text not null default '{}',
                created_at timestamptz not null default now(),
                primary key (scope, step, caller, idempotency_key)
            );
            create table disclosure_events (
                application_id uuid not null,
                disclosure_id uuid not null,
                step text not null,
                host text not null,
                at timestamptz not null default now()
            );
            """);

        foreach (var (user, role) in new (string User, string Role)[]
        {
            ("preparer.1", "Preparer"),
            ("approver.1", "Company Approver"),
            ("examiner.1", "EGX Examiner"),
            ("examiner.2", "EGX Examiner"),
        })
        {
            await ExecuteAsync(
                "insert into application_membership (application_id, username, role) values (@application, @user, @role)",
                ("application", applicationId), ("user", user), ("role", role));
            var raw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            await ExecuteAsync(
                "insert into api_tokens (token_hash, username) values (@hash, @user)",
                ("hash", Hash(raw)), ("user", user));
            tokens[user] = raw;
        }

        var blockedProxyPort = ClosedPort();
        hostA = await SliceWorkerProcess.StartAsync(HostAName, connection, applicationId, blockedProxyPort);
        hostB = await SliceWorkerProcess.StartAsync(HostBName, connection, applicationId, blockedProxyPort);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await Task.WhenAll(DisposeAsync(hostA), DisposeAsync(hostB));
            hostA = null;
            hostB = null;
        }
        finally
        {
            if (databaseCreated)
            {
                await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
                await admin.OpenAsync();
                await using var drop = new NpgsqlCommand($"drop database {databaseName} with (force)", admin);
                await drop.ExecuteNonQueryAsync();
            }
        }

        static async Task DisposeAsync(SliceWorkerProcess? worker)
        {
            if (worker != null)
                await worker.DisposeAsync();
        }
    }

    public async Task KillHostAAsync()
    {
        var worker = HostA;
        hostA = null;
        await worker.KillAsync(requireRunning: true);
    }

    public async Task<bool> OutboundBlockedAsync(SliceWorkerProcess host)
    {
        using var response = await host.Client.GetAsync($"{host.BaseUrl}/canary/outbound");
        response.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("outboundBlocked").GetBoolean();
    }

    public async Task<(int Status, Guid? DisclosureId)> SubmitPreparerFormAsync(
        SliceWorkerProcess host, string user, string body) =>
        await PostAsync(host, "/apps/disclosure/forms/preparer/submissions", body, user);

    public async Task<(int Status, string? Body)> SubmitApprovalFormAsync(
        SliceWorkerProcess host, string user, string step, Guid disclosureId) =>
        await PostRawAsync(host, $"/apps/disclosure/forms/{step}/submissions",
            $$"""{"disclosureId":"{{disclosureId}}"}""", user);

    public async Task<(int Status, Guid? DisclosureId)> StartViaEndpointAsync(
        SliceWorkerProcess host, string token, string body, string idempotencyKey)
    {
        var (status, response) = await PostTokenRawAsync(
            host, "/api/runtime/disclosure/v1/disclosures", body, token, idempotencyKey);
        return (status, ParseDisclosureId(response));
    }

    public async Task<(int Status, string Body)> ApproveViaEndpointAsync(
        SliceWorkerProcess host, string token, Guid disclosureId, string step, string body, string idempotencyKey) =>
        await PostTokenRawAsync(host, $"/api/runtime/disclosure/v1/disclosures/{disclosureId}/steps/{step}/approve", body, token, idempotencyKey);

    public async Task<(int Status, DisclosureStatus? Disclosure)> GetStatusAsync(SliceWorkerProcess host, Guid disclosureId)
    {
        using var response = await host.Client.GetAsync($"{host.BaseUrl}/api/runtime/disclosure/v1/disclosures/{disclosureId}");
        if (response.StatusCode == HttpStatusCode.NotFound)
            return ((int)response.StatusCode, null);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        return ((int)response.StatusCode, new(
            root.GetProperty("state").GetString()!,
            root.TryGetProperty("pendingStep", out var step) && step.ValueKind != JsonValueKind.Null ? step.GetString() : null,
            root.GetProperty("advanceInFlight").GetBoolean()));
    }

    public async Task WaitForPendingStepAsync(SliceWorkerProcess host, Guid disclosureId, string step) =>
        await TwoHostElsaCluster.WaitUntilAsync(async () =>
        {
            var (_, disclosure) = await GetStatusAsync(host, disclosureId);
            return disclosure is { AdvanceInFlight: false } && disclosure.PendingStep == step;
        }, $"the Disclosure to wait at step '{step}'");

    public async Task<DisclosureStatus> WaitForFinishedAsync(SliceWorkerProcess host, Guid disclosureId)
    {
        DisclosureStatus? disclosure = null;
        await TwoHostElsaCluster.WaitUntilAsync(async () =>
        {
            var (_, current) = await GetStatusAsync(host, disclosureId);
            disclosure = current;
            return current is { State: "Finished", AdvanceInFlight: false };
        }, "the Disclosure Workflow Instance to finish");
        return disclosure!;
    }

    public async Task<IReadOnlyList<(string Step, string Host)>> EventsAsync(Guid disclosureId)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        await using var command = new NpgsqlCommand("""
            select step, host from disclosure_events
            where application_id = @application and disclosure_id = @disclosure
            order by at, step
            """, database);
        command.Parameters.AddWithValue("application", applicationId);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        await using var rows = await command.ExecuteReaderAsync();
        var events = new List<(string, string)>();
        while (await rows.ReadAsync())
            events.Add((rows.GetString(0), rows.GetString(1)));
        return events;
    }

    public async Task<int> DisclosureCountAsync()
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select count(*)::int from disclosures where application_id = @application", database);
        command.Parameters.AddWithValue("application", applicationId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    public async Task<int> FormSubmissionCountAsync(Guid disclosureId)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select count(*)::int from form_submissions where application_id = @application and disclosure_id = @disclosure", database);
        command.Parameters.AddWithValue("application", applicationId);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(int Status, Guid? DisclosureId)> PostAsync(
        SliceWorkerProcess host, string path, string body, string actingUser)
    {
        var (status, raw) = await PostRawAsync(host, path, body, actingUser);
        return (status, ParseDisclosureId(raw));
    }

    private static Guid? ParseDisclosureId(string? body)
    {
        if (body is null)
            return null;
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("disclosureId", out var id) ? id.GetGuid() : null;
    }

    private async Task<(int Status, string? Body)> PostRawAsync(SliceWorkerProcess host, string path, string body, string actingUser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, host.BaseUrl + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acting-User", actingUser);
        using var response = await host.Client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<(int Status, string Body)> PostTokenRawAsync(
        SliceWorkerProcess host, string path, string body, string token, string? idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, host.BaseUrl + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await host.Client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        await using var command = new NpgsqlCommand(sql, database);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public sealed record DisclosureStatus(string State, string? PendingStep, bool AdvanceInFlight);

public sealed class SliceWorkerProcess : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly Process process;
    private readonly Task<string> diagnostics;

    private SliceWorkerProcess(Process process, string baseUrl)
    {
        this.process = process;
        BaseUrl = baseUrl;
        Client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        diagnostics = process.StandardError.ReadToEndAsync();
    }

    public string BaseUrl { get; }

    public HttpClient Client { get; }

    public static async Task<SliceWorkerProcess> StartAsync(string name, string connection, Guid applicationId, int blockedProxyPort)
    {
        var port = ClosedPort();
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(typeof(DisclosureWorker).Assembly.Location);
        start.ArgumentList.Add(name);
        start.Environment[DisclosureWorker.SwitchVariable] = "1";
        start.Environment[DisclosureWorker.ConnectionVariable] = connection;
        start.Environment[DisclosureWorker.PortVariable] = port.ToString();
        start.Environment[DisclosureWorker.ApplicationVariable] = applicationId.ToString();
        // ADR-0010 proof setup: every outbound HTTP from this host must fail.
        start.Environment["HTTP_PROXY"] = $"http://127.0.0.1:{blockedProxyPort}";
        start.Environment["HTTPS_PROXY"] = $"http://127.0.0.1:{blockedProxyPort}";
        start.Environment["ALL_PROXY"] = $"http://127.0.0.1:{blockedProxyPort}";
        start.Environment["NO_PROXY"] = "";

        var process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start the slice worker {name}.");
        try
        {
            var baseUrl = await process.StandardOutput.ReadLineAsync().WaitAsync(Timeout)
                ?? throw new InvalidOperationException(
                    $"Slice worker {name} stopped during startup. {await process.StandardError.ReadToEndAsync()}");
            return new SliceWorkerProcess(process, baseUrl);
        }
        catch
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    public async Task KillAsync(bool requireRunning = false)
    {
        using (process)
        {
            if (requireRunning)
                Assert.False(process.HasExited, "The slice worker exited before the test could kill it.");
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(Timeout);
        }

        Client.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(Timeout);
            Assert.True(process.ExitCode == 0, await diagnostics.WaitAsync(Timeout));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            Client.Dispose();
        }
    }

    private static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
