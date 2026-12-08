using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Distributed.Extensions;
using Medallion.Threading.Postgres;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Elsa.Workflows.Runtime.Messages;

namespace EgxGenesis.Api.Tests.Spikes.Disclosure;

// The issue #53 slice worker: one "host" of the two-host proof (ADR-0044). It owns its
// Elsa services and process-local caches, serves the thin Runtime API (Forms submissions
// and Step Endpoints), and runs the outbox worker that lets Elsa advance the Workflow
// after each committed completion (ADR-0013). Outbound internet is blocked by pointing
// HTTP(S)_PROXY at a closed loopback port; the canary route proves the block is real.
internal static class DisclosureWorker
{
    internal const string SwitchVariable = "EGX_DISCLOSURE_WORKER";
    internal const string ConnectionVariable = "EGX_P53_TEST_DATABASE";
    internal const string PortVariable = "EGX_P53_TEST_PORT";
    internal const string ApplicationVariable = "EGX_P53_TEST_APPLICATION";

    public static async Task Main(string[] args)
    {
        if (args.Length != 1)
            throw new ArgumentException("Expected one slice worker name.");

        var name = args[0];
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable)
            ?? throw new InvalidOperationException("A slice test database is required.");
        var port = Environment.GetEnvironmentVariable(PortVariable)
            ?? throw new InvalidOperationException("A slice test port is required.");
        var applicationId = Guid.Parse(Environment.GetEnvironmentVariable(ApplicationVariable)
            ?? throw new InvalidOperationException("A slice application id is required."));
        var protocol = Console.Out;
        Console.SetOut(Console.Error);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.AddFilter(level => level >= LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddSingleton(new DisclosureStore(connection, applicationId, name));
        builder.Services.AddHostedService<DisclosureOutboxWorker>();
        builder.Services.AddElsa(elsa => elsa
            .UseWorkflowManagement(management => management.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection)))
            .UseWorkflowRuntime(runtime =>
            {
                runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connection));
                runtime.UseDistributedRuntime();
                runtime.DistributedLockProvider = _ => new PostgresDistributedSynchronizationProvider(connection);
                runtime.DistributedLockingOptions = options => options.LockAcquisitionTimeout = TimeSpan.FromSeconds(10);
            })
            .AddWorkflow<DisclosureWorkflow>()
            .AddActivity<WaitForDisclosureStep>()
            .AddActivity<RecordDisclosureFinished>());

        var app = builder.Build();
        var api = new DisclosureRuntimeApi(app.Services);
        app.MapGet("/canary/outbound", api.OutboundCanaryAsync);
        app.MapPost("/apps/disclosure/forms/preparer/submissions", api.SubmitPreparerFormAsync);
        app.MapPost("/apps/disclosure/forms/{step}/submissions", api.SubmitApprovalFormAsync);
        app.MapPost("/api/runtime/disclosure/v1/disclosures", api.StartDisclosureAsync);
        app.MapPost("/api/runtime/disclosure/v1/disclosures/{id}/steps/{step}/approve", api.ApproveStepAsync);
        app.MapGet("/api/runtime/disclosure/v1/disclosures/{id}", api.GetDisclosureAsync);
        await app.StartAsync();
        await protocol.WriteLineAsync($"http://127.0.0.1:{port}");
        await protocol.FlushAsync();

        while (await Console.In.ReadLineAsync() is not null)
        {
        }

        await app.StopAsync();
    }
}

internal sealed class StepNotPendingException(string step) : InvalidOperationException($"The step '{step}' is not pending on this Disclosure.");

internal sealed class DisclosureRuntimeApi(IServiceProvider services)
{
    private DisclosureStore Store => services.GetRequiredService<DisclosureStore>();

    public async Task OutboundCanaryAsync(HttpContext context)
    {
        // With the worker's HTTP(S)_PROXY pointing at a closed loopback port, any
        // outbound HTTP must fail; a pass here would mean the block is not in force.
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var body = await client.GetStringAsync("http://offline-canary.egx.invalid/");
            await WriteJsonAsync(context, StatusCodes.Status200OK, $$"""{"outboundBlocked":false,"body":{{JsonValue.Create(body)?.ToJsonString()}}}""");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            await WriteJsonAsync(context, StatusCodes.Status200OK, """{"outboundBlocked":true}""");
        }
    }

    public async Task SubmitPreparerFormAsync(HttpContext context) =>
        await HandleAsync(context, tokenAuthorized: false, role: DisclosureSteps.RoleFor(DisclosureSteps.Preparer), async user =>
        {
            var body = await ReadBodyAsync(context);
            if (!TryReadDraft(body, out var title, out var amount, out var error))
                return Problem(StatusCodes.Status422UnprocessableEntity, error!);
            var disclosureId = Guid.NewGuid();
            await using (var database = await Store.OpenAsync())
            await using (var transaction = await database.BeginTransactionAsync())
            {
                await InsertDisclosureAsync(database, transaction, disclosureId, title!, amount, user);
                await InsertFormSubmissionAsync(database, transaction, disclosureId, DisclosureSteps.Preparer, user, body!);
                await transaction.CommitAsync();
            }

            // shortcut: the Workflow start is not inside the submission transaction; a crash between
            // the commits leaves a WithPreparer Disclosure with no instance (Phase 2 adds reconcile).
            await StartWorkflowAsync(disclosureId);
            return (StatusCodes.Status201Created, $$"""{"disclosureId":"{{disclosureId}}","state":"WithPreparer"}""");
        });

    public async Task SubmitApprovalFormAsync(HttpContext context)
    {
        var step = Convert.ToString(context.Request.RouteValues["step"]) ?? "";
        if (!DisclosureSteps.ApprovalSteps.Contains(step))
        {
            await ProblemAsync(context, StatusCodes.Status404NotFound, "Unknown form.");
            return;
        }

        await HandleAsync(context, tokenAuthorized: false, role: DisclosureSteps.RoleFor(step), async user =>
        {
            var body = await ReadBodyAsync(context);
            if (!TryReadDisclosureId(body, out var disclosureId, out var error))
                return Problem(StatusCodes.Status422UnprocessableEntity, error!);
            var claimed = await CompleteStepAsync(disclosureId, step, user, (database, transaction) =>
                InsertFormSubmissionAsync(database, transaction, disclosureId, step, user, body!));
            if (!claimed)
                return Problem(StatusCodes.Status409Conflict, $"The step '{step}' is not pending on this Disclosure.");
            return (StatusCodes.Status200OK, $$"""{"disclosureId":"{{disclosureId}}","step":"{{step}}","outcome":"Approve"}""");
        });
    }

    public async Task StartDisclosureAsync(HttpContext context) =>
        await HandleAsync(context, tokenAuthorized: true, role: DisclosureSteps.RoleFor(DisclosureSteps.Preparer), async user =>
        {
            var body = await ReadBodyAsync(context);
            if (!TryReadDraft(body, out var title, out var amount, out var error))
                return Problem(StatusCodes.Status422UnprocessableEntity, error!);
            var key = IdempotencyKey(context);
            if (key is null)
                return Problem(StatusCodes.Status400BadRequest, "Missing Idempotency-Key.");
            var fingerprint = Fingerprint(body!);
            var disclosureId = Guid.NewGuid();
            var response = $$"""{"disclosureId":"{{disclosureId}}","state":"WithPreparer"}""";

            await using (var database = await Store.OpenAsync())
            await using (var transaction = await database.BeginTransactionAsync())
            {
                if (!await Store.TryClaimIdempotencySlotAsync(database, transaction, "start", "start", user, key, fingerprint))
                {
                    var replay = await ReadStoredAsync(context, database, transaction, "start", "start", user, key, fingerprint);
                    await transaction.CommitAsync();
                    return replay;
                }

                await InsertDisclosureAsync(database, transaction, disclosureId, title!, amount, user);
                await transaction.CommitAsync();
            }

            // Phase 2 (inside the transaction) covers a crash here: the slot stays
            // "in progress" and the caller gets 409 instead of a second Disclosure.
            await StartWorkflowAsync(disclosureId);

            await using (var database = await Store.OpenAsync())
            await using (var transaction = await database.BeginTransactionAsync())
            {
                await Store.StoreIdempotencyResponseAsync(database, transaction, "start", "start", user, key, StatusCodes.Status201Created, response);
                await transaction.CommitAsync();
            }

            return (StatusCodes.Status201Created, response);
        });

    public async Task ApproveStepAsync(HttpContext context)
    {
        var disclosureId = Guid.Parse(Convert.ToString(context.Request.RouteValues["id"]) ?? Guid.Empty.ToString());
        var step = Convert.ToString(context.Request.RouteValues["step"]) ?? "";
        if (!DisclosureSteps.ApprovalSteps.Contains(step))
        {
            await ProblemAsync(context, StatusCodes.Status404NotFound, "Unknown step Endpoint.");
            return;
        }

        await HandleAsync(context, tokenAuthorized: true, role: DisclosureSteps.RoleFor(step), async user =>
        {
            var body = await ReadBodyAsync(context);
            var key = IdempotencyKey(context);
            if (key is null)
                return Problem(StatusCodes.Status400BadRequest, "Missing Idempotency-Key.");
            try
            {
                return await RunIdempotentAsync(context, disclosureId.ToString(), step, user, key, Fingerprint(body ?? ""),
                    async (database, transaction) => await Store.CompleteStepAsync(database, transaction, disclosureId, step, user)
                        ? (StatusCodes.Status200OK, $$"""{"disclosureId":"{{disclosureId}}","step":"{{step}}","outcome":"Approve"}""")
                        : throw new StepNotPendingException(step));
            }
            catch (StepNotPendingException)
            {
                return Problem(StatusCodes.Status409Conflict, $"The step '{step}' is not pending on this Disclosure.");
            }
        });
    }

    public async Task GetDisclosureAsync(HttpContext context)
    {
        var disclosureId = Guid.Parse(Convert.ToString(context.Request.RouteValues["id"]) ?? Guid.Empty.ToString());
        try
        {
            var disclosure = await Store.ReadDisclosureAsync(disclosureId);
            await WriteJsonAsync(context, StatusCodes.Status200OK,
                $$"""{"disclosureId":"{{disclosureId}}","state":"{{disclosure.State}}","pendingStep":{{(disclosure.PendingStep is null ? "null" : $"\"{disclosure.PendingStep}\"")}},"advanceInFlight":{{(disclosure.HasPendingOutbox ? "true" : "false")}}}""");
        }
        catch (KeyNotFoundException)
        {
            await ProblemAsync(context, StatusCodes.Status404NotFound, "Disclosure not found.");
        }
    }

    /// <summary>Claim the slot, run the action and store its response in one transaction; replay otherwise (ADR-0008 pattern from gate P8).</summary>
    private async Task<(int Status, string Body)> RunIdempotentAsync(
        HttpContext context, string scope, string step, string user, string key, string fingerprint,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<(int Status, string Body)>> action)
    {
        await using var database = await Store.OpenAsync();
        await using var transaction = await database.BeginTransactionAsync();
        if (!await Store.TryClaimIdempotencySlotAsync(database, transaction, scope, step, user, key, fingerprint))
            return await ReadStoredAsync(context, database, transaction, scope, step, user, key, fingerprint);

        var result = await action(database, transaction);
        await Store.StoreIdempotencyResponseAsync(database, transaction, scope, step, user, key, result.Status, result.Body);
        await transaction.CommitAsync();
        return result;
    }

    private async Task<(int Status, string Body)> ReadStoredAsync(
        HttpContext context, NpgsqlConnection database, NpgsqlTransaction transaction,
        string scope, string step, string user, string key, string fingerprint)
    {
        var stored = await Store.ReadIdempotencyAsync(database, transaction, scope, step, user, key);
        if (stored is null)
            return Problem(StatusCodes.Status500InternalServerError, "The idempotency record vanished.");
        if (stored.Fingerprint != fingerprint)
            return Problem(StatusCodes.Status422UnprocessableEntity, "Idempotency-Key reused with a different payload.");
        if (stored.Status == 0)
            return Problem(StatusCodes.Status409Conflict, "Original request still in progress.");
        return (stored.Status, stored.Body);
    }

    private async Task<bool> CompleteStepAsync(Guid disclosureId, string step, string user, Func<NpgsqlConnection, NpgsqlTransaction, Task>? insideTransaction = null)
    {
        await using var database = await Store.OpenAsync();
        await using var transaction = await database.BeginTransactionAsync();
        var claimed = await Store.CompleteStepAsync(database, transaction, disclosureId, step, user);
        if (claimed)
        {
            if (insideTransaction is not null)
                await insideTransaction(database, transaction);
            await transaction.CommitAsync();
        }

        return claimed;
    }

    private async Task StartWorkflowAsync(Guid disclosureId)
    {
        await using var scope = services.CreateAsyncScope();
        var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        var result = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(DisclosureWorkflow.DefinitionId, VersionOptions.Published),
            CorrelationId = disclosureId.ToString(),
        });
        await using var database = await Store.OpenAsync();
        await using var command = new NpgsqlCommand("""
            update disclosures set workflow_instance_id = @instance
            where application_id = @application and id = @disclosure and workflow_instance_id is null
            """, database);
        command.Parameters.AddWithValue("instance", result.WorkflowInstanceId);
        command.Parameters.AddWithValue("application", Store.ApplicationId);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertDisclosureAsync(NpgsqlConnection database, NpgsqlTransaction transaction, Guid disclosureId, string title, decimal amount, string user)
    {
        await using var command = new NpgsqlCommand("""
            insert into disclosures (application_id, id, state, title, amount_egp, created_by)
            values (@application, @id, 'WithPreparer', @title, @amount, @user)
            """, database) { Transaction = transaction };
        command.Parameters.AddWithValue("application", Store.ApplicationId);
        command.Parameters.AddWithValue("id", disclosureId);
        command.Parameters.AddWithValue("title", title);
        command.Parameters.AddWithValue("amount", amount);
        command.Parameters.AddWithValue("user", user);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertFormSubmissionAsync(NpgsqlConnection database, NpgsqlTransaction transaction, Guid disclosureId, string step, string user, string payload)
    {
        await using var command = new NpgsqlCommand("""
            insert into form_submissions (application_id, disclosure_id, step, payload, submitted_by)
            values (@application, @disclosure, @step, @payload::jsonb, @user)
            """, database) { Transaction = transaction };
        command.Parameters.AddWithValue("application", Store.ApplicationId);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        command.Parameters.AddWithValue("step", step);
        command.Parameters.AddWithValue("payload", payload);
        command.Parameters.AddWithValue("user", user);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Shared server-side validators for the preparer Form and its Step Endpoint (ADR-0030, ADR-0017).</summary>
    private static bool TryReadDraft(string? body, out string? title, out decimal amount, out string? error)
    {
        title = null;
        amount = 0;
        error = null;
        JsonNode? node;
        try
        {
            node = body is null ? null : JsonNode.Parse(body);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "Malformed JSON body.";
            return false;
        }

        if (node is not JsonObject draft)
        {
            error = "A JSON object body is required.";
            return false;
        }

        var rawTitle = draft["title"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(rawTitle) || rawTitle.Length > 200)
        {
            error = "Field 'title' is required and must be at most 200 characters.";
            return false;
        }

        var rawAmount = draft["amountEgp"];
        if (rawAmount is null || !decimal.TryParse(rawAmount.ToJsonString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount)
            || amount < 0 || amount > 9999999999999999.99m)
        {
            error = "Field 'amountEgp' must be a number between 0 and 9999999999999999.99.";
            return false;
        }

        title = rawTitle.Trim();
        return true;
    }

    private static bool TryReadDisclosureId(string? body, out Guid disclosureId, out string? error)
    {
        disclosureId = Guid.Empty;
        error = null;
        JsonNode? node;
        try
        {
            node = body is null ? null : JsonNode.Parse(body);
        }
        catch (System.Text.Json.JsonException)
        {
            error = "Malformed JSON body.";
            return false;
        }

        if (node is not JsonObject payload || !Guid.TryParse(payload["disclosureId"]?.GetValue<string>(), out disclosureId))
        {
            error = "Field 'disclosureId' must be a Disclosure id.";
            return false;
        }

        return true;
    }

    private async Task HandleAsync(HttpContext context, bool tokenAuthorized, string role, Func<string, Task<(int Status, string Body)>> action)
    {
        string user;
        if (tokenAuthorized)
        {
            var token = BearerToken(context);
            if (token is null || await Store.ReadTokenUserAsync(Hash(token)) is not { } tokenUser)
            {
                await ProblemAsync(context, StatusCodes.Status401Unauthorized, "Missing, invalid or revoked bearer token.");
                return;
            }

            user = tokenUser;
        }
        else
        {
            user = context.Request.Headers["X-Acting-User"].ToString();
            if (user.Length == 0)
            {
                await ProblemAsync(context, StatusCodes.Status401Unauthorized, "Missing acting user.");
                return;
            }
        }

        if (!await Store.HasRoleAsync(user, role))
        {
            await ProblemAsync(context, StatusCodes.Status403Forbidden, $"The user does not hold the '{role}' Application Role.");
            return;
        }

        var (status, body) = await action(user);
        await WriteJsonAsync(context, status, body, status >= 400 ? "application/problem+json" : "application/json");
    }

    private static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length < 8)
            return null;
        var token = header["Bearer ".Length..].Trim();
        return token.Length > 0 ? token : null;
    }

    private static string? IdempotencyKey(HttpContext context)
    {
        var key = context.Request.Headers["Idempotency-Key"].ToString().Trim();
        return key.Length > 0 ? key : null;
    }

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    // shortcut: fingerprint is the SHA-256 of the re-serialized JSON; property-order differences
    // fingerprint differently here, Phase 4 must canonicalize (JCS) before hashing (as in gate P8).
    private static string Fingerprint(string body)
    {
        string canonical;
        try
        {
            canonical = JsonNode.Parse(body)?.ToJsonString() ?? "";
        }
        catch (System.Text.Json.JsonException)
        {
            canonical = body;
        }

        return Hash(canonical);
    }

    private static async Task<string?> ReadBodyAsync(HttpContext context)
    {
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        return body.Length > 0 ? body : null;
    }

    private static (int Status, string Body) Problem(int status, string title) =>
        (status, $$"""{"type":"urn:egx:problem:{{status}}","title":{{JsonValue.Create(title)?.ToJsonString()}},"status":{{status}}}""");

    private static Task ProblemAsync(HttpContext context, int status, string title) =>
        WriteJsonAsync(context, status, Problem(status, title).Body, "application/problem+json");

    private static async Task WriteJsonAsync(HttpContext context, int status, string body, string contentType = "application/json")
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        await context.Response.WriteAsync(body);
    }
}
