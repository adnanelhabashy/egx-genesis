using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Plugins;
using EgxGenesis.Persistence;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Quartz;

namespace EgxGenesis.Modules.Workflows;

/// <summary>The result of reserving one Entry Point start (#178): the caller's startId and the
/// Business Record created for it.</summary>
public sealed record StartOutcome(Guid StartId, Guid RecordId);

/// <summary>An Entry Point the caller may start (#178).</summary>
public sealed record EntryPointInfo(string Key, string FormKey, string WorkflowKey, string RecordEntity);

/// <summary>What submitting a Form outside the Start screen may do (#542): the Entry Points
/// that use the Form and the caller may start, or that it has some but the caller may start none.
/// With neither, the Form belongs to no Entry Point and only saves its record.</summary>
public sealed record FormSubmission(IReadOnlyList<EntryPointInfo> EntryPoints, bool StartDenied);

public enum StartRefusal
{
    NotFound,
    Denied,
    Invalid,
}

/// <summary>A start the API must answer as a refusal (#178): the Entry Point does not exist,
/// the caller holds no start permission, or the Form data is invalid. Nothing is committed.</summary>
public sealed class EntryPointStartRefusedException(StartRefusal reason,
    IReadOnlyList<RecordError>? errors = null)
    : Exception(reason switch
    {
        StartRefusal.NotFound => "No Entry Point with that key is in the active Release.",
        StartRefusal.Denied => "The caller holds no start permission on the Entry Point's Workflow.",
        _ => errors?.FirstOrDefault()?.Message ?? "The Form data is invalid.",
    })
{
    public StartRefusal Reason { get; } = reason;
    public IReadOnlyList<RecordError> Errors { get; } = errors ?? [];
}

/// <summary>A new start of a Workflow that uses a disabled Code Plugin is refused with 409
/// (ADR-0056, #163). Running instances keep the already-registered Activity.</summary>
public sealed class PluginDisabledException(string pluginId) : Exception($"plugin_disabled: {pluginId}")
{
    public string PluginId { get; } = pluginId;
}

public interface IEntryPointStarts
{
    Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        CancellationToken cancellationToken = default);
    Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        ApplicationTransaction transaction, CancellationToken cancellationToken = default);
    Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        ApplicationTransaction transaction, CancellationToken cancellationToken, PartnerScope? partnerOverride);
    Task ReconcileStartsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EntryPointInfo>> ListAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);
    Task<FormSubmission> FormSubmissionAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string formKey, CancellationToken cancellationToken = default);
}

/// <summary>The worker's start path (#178): the single Reserved -> Starting claim decides who
/// starts an attempt, so a retry, a second host and the reconcile sweep never start it twice.</summary>
public interface IWorkflowStartProcessor
{
    /// <summary>Claims and starts every Reserved attempt of every Application.</summary>
    Task ProcessPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>Claims and starts one attempt now; false when another caller holds it.</summary>
    Task<bool> ProcessAsync(Guid applicationId, Guid requesterId, Guid startId,
        CancellationToken cancellationToken = default);
}

/// <summary>Fires an Application's Entry Point cron (#178). The worker's one clustered Quartz
/// job calls it every minute; two hosts that fire the same minute insert one start row.</summary>
public interface IEntryPointSchedule
{
    Task FireAsync(DateTimeOffset fireTimeUtc, CancellationToken cancellationToken = default);
}

internal sealed class EntryPointStarts(Func<string> connectionString, Func<string?>? appConnectionString,
    IRecords? records, IApplications? applications, IAccess? access, IPartnerScope? partnerScope,
    PluginRegistry? plugins, IServiceProvider services) : IEntryPointStarts, IWorkflowStartProcessor,
    IEntryPointSchedule
{
    private const string ReservedToStarting =
        """
        UPDATE workflows.workflow_starts
        SET state = 'Starting', claimed_at = now()
        WHERE application_id = $1 AND requester_id = $2 AND start_id = $3
          AND (state = 'Reserved'
               OR (state = 'Starting' AND claimed_at < now() - interval '2 minutes'))
        RETURNING entry_point, record_id, release_no
        """;

    private const string PendingStarts =
        """
        SELECT requester_id, start_id FROM workflows.workflow_starts
        WHERE application_id = $1 AND state = 'Reserved'
        ORDER BY created_at, requester_id, start_id
        LIMIT 16
        """;

    private const string StaleStarts =
        """
        SELECT requester_id, start_id FROM workflows.workflow_starts
        WHERE application_id = $1
          AND (state = 'Reserved'
               OR (state = 'Starting' AND claimed_at < now() - interval '2 minutes'))
        ORDER BY created_at, requester_id, start_id
        LIMIT 16
        """;

    private string? resolved;

    /// <summary>Reserves one start (#178) in one transaction: the start row, the Business
    /// Record created through Records (#172) and the record link commit together or not at
    /// all. A repeated startId returns the first result; another caller's startId is a
    /// different row keyed by that caller.</summary>
    public Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        CancellationToken cancellationToken = default) =>
        ReserveCoreAsync(applicationId, actorId, groups, key, startId, data, null, cancellationToken, null);

    public Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        ApplicationTransaction transaction, CancellationToken cancellationToken = default) =>
        ReserveCoreAsync(applicationId, actorId, groups, key, startId, data, transaction, cancellationToken, null);

    public Task<StartOutcome> ReserveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        ApplicationTransaction transaction, CancellationToken cancellationToken, PartnerScope? partnerOverride) =>
        ReserveCoreAsync(applicationId, actorId, groups, key, startId, data, transaction, cancellationToken,
            partnerOverride);

    private async Task<StartOutcome> ReserveCoreAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string key, Guid startId, JsonElement data,
        ApplicationTransaction? transaction, CancellationToken cancellationToken, PartnerScope? partnerOverride)
    {
        groups ??= [];
        // One Release for every read: a Publish that lands mid-request must not mix an
        // EntryPoint of one Release with a Form or Data Model of the next.
        var releaseNo = await Applications().GetActiveReleaseNoAsync(applicationId, cancellationToken)
            ?? throw new EntryPointStartRefusedException(StartRefusal.NotFound);
        var definition = await Applications().GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.EntryPoint, key, cancellationToken);
        if (definition is null
            || !EntryPointDefinition.TryParse(definition.Content, out var entryPoint, out _))
            throw new EntryPointStartRefusedException(StartRefusal.NotFound);
        if (!await Access().CanAsync(applicationId, actorId, groups, "start",
                $"Workflow.{entryPoint!.WorkflowKey}", cancellationToken))
            throw new EntryPointStartRefusedException(StartRefusal.Denied);
        await EnsurePluginsEnabledAsync(applicationId, releaseNo, entryPoint.WorkflowKey, cancellationToken);

        var partner = partnerOverride
            ?? (transaction is null
                ? await PartnerResolver().ResolveAsync(applicationId, actorId, groups, cancellationToken)
                : null);
        var model = await Applications().GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.DataModel, entryPoint.RecordEntity, cancellationToken);
        if (model is null)
            throw Invalid(new RecordError("$",
                $"""The Release has no Data Model for Entity "{entryPoint.RecordEntity}"."""));
        var form = await Applications().GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.Form, entryPoint.FormKey, cancellationToken);

        if (transaction is null)
        {
            await using var scope = await ApplicationScope.BeginAsync(AppConnectionString(),
                "egx_workflows", applicationId, actorId, partner!, cancellationToken, groups);
            var outcome = await ReserveInTransactionAsync(scope, applicationId, actorId, groups, key,
                startId, data, releaseNo, entryPoint, model, form, partner, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
            return outcome;
        }

        transaction.SetRole("egx_workflows");
        return await ReserveInTransactionAsync(transaction, applicationId, actorId, groups, key,
            startId, data, releaseNo, entryPoint, model, form, partnerOverride ?? partner, cancellationToken);
    }

    private async Task<StartOutcome> ReserveInTransactionAsync(ApplicationTransaction scope,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string key, Guid startId,
        JsonElement data, int releaseNo, EntryPointDefinition entryPoint,
        ActiveDefinition model, ActiveDefinition? form, PartnerScope? partner,
        CancellationToken cancellationToken)
    {
        var existing = await ClaimReservedRowAsync(scope, applicationId, actorId, startId, key,
            releaseNo, cancellationToken);
        if (existing is { } recorded)
        {
            // The row already exists: the first result, whatever this request carried.
            return recorded;
        }

        var payload = data.ValueKind == JsonValueKind.Undefined ? "{}" : data.GetRawText();
        var written = await Records().CreateAsync(applicationId, actorId, groups, entryPoint.RecordEntity,
            model.Version, payload, form?.Content, scope, cancellationToken, partnerOverride: partner);
        if (written.Outcome != RecordOutcome.Ok)
        {
            if (written.Outcome == RecordOutcome.Denied)
                throw new EntryPointStartRefusedException(StartRefusal.Denied);
            var errors = written.Errors ?? [new RecordError("$", "The Form data is invalid.")];
            throw Invalid([.. errors]);
        }
        var recordId = written.Id!.Value;

        scope.SetRole("egx_workflows");
        await using (var link = new NpgsqlCommand(
            """
            UPDATE workflows.workflow_starts SET record_id = $4
            WHERE application_id = $1 AND requester_id = $2 AND start_id = $3
            """, scope.Connection, scope.Transaction))
        {
            link.Parameters.AddWithValue(applicationId);
            link.Parameters.AddWithValue(actorId);
            link.Parameters.AddWithValue(startId);
            link.Parameters.AddWithValue(recordId);
            await link.ExecuteNonQueryAsync(cancellationToken);
        }
        return new StartOutcome(startId, recordId);
    }

    public async Task<IReadOnlyList<EntryPointInfo>> ListAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        (await SplitByStartAsync(applicationId, actorId, groups, null, cancellationToken)).Allowed;

    public async Task<FormSubmission> FormSubmissionAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string formKey, CancellationToken cancellationToken = default)
    {
        var (allowed, denied) = await SplitByStartAsync(applicationId, actorId, groups, formKey, cancellationToken);
        return new FormSubmission(allowed, allowed.Count == 0 && denied);
    }

    // The active Release's Entry Points, of one Form when formKey is given.
    private async Task<(IReadOnlyList<EntryPointInfo> Allowed, bool Denied)> SplitByStartAsync(
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, string? formKey,
        CancellationToken cancellationToken)
    {
        groups ??= [];
        var entryPoints = new List<EntryPointInfo>();
        var denied = false;
        foreach (var definition in await Applications().GetActiveDefinitionsAsync(applicationId,
                     DefinitionKind.EntryPoint, cancellationToken))
        {
            if (!EntryPointDefinition.TryParse(definition.Content, out var entryPoint, out _))
                continue;
            if (formKey is not null && entryPoint!.FormKey != formKey)
                continue;
            if (!await Access().CanAsync(applicationId, actorId, groups, "start",
                    $"Workflow.{entryPoint!.WorkflowKey}", cancellationToken))
            {
                denied = true;
                continue;
            }
            entryPoints.Add(new EntryPointInfo(definition.Key, entryPoint.FormKey,
                entryPoint.WorkflowKey, entryPoint.RecordEntity));
        }
        return (entryPoints, denied);
    }

    /// <summary>The sweep (#178): starts attempts a host missed or abandoned. A Starting row
    /// younger than two minutes is the live claim of another host and is left alone.</summary>
    public async Task ReconcileStartsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var application in await Applications().ListAsync(cancellationToken))
            await StartRowsAsync(application.Id, StaleStarts, cancellationToken);
    }

    public async Task ProcessPendingAsync(CancellationToken cancellationToken = default)
    {
        foreach (var application in await Applications().ListAsync(cancellationToken))
            await StartRowsAsync(application.Id, PendingStarts, cancellationToken);
    }

    public Task<bool> ProcessAsync(Guid applicationId, Guid requesterId, Guid startId,
        CancellationToken cancellationToken = default) =>
        StartAsync(applicationId, requesterId, startId, cancellationToken);

    /// <summary>One clustered trigger fires every minute; each Entry Point whose own
    /// five-field cron matches that minute gets one start row keyed by a UUIDv5 of its
    /// Application, key and fire time, so a second host firing it inserts nothing.</summary>
    public async Task FireAsync(DateTimeOffset fireTimeUtc, CancellationToken cancellationToken = default)
    {
        var fireMinute = new DateTimeOffset(fireTimeUtc.UtcDateTime.Year, fireTimeUtc.UtcDateTime.Month,
            fireTimeUtc.UtcDateTime.Day, fireTimeUtc.UtcDateTime.Hour, fireTimeUtc.UtcDateTime.Minute, 0,
            TimeSpan.Zero);
        foreach (var application in await Applications().ListAsync(cancellationToken))
        {
            var releaseNo = await Applications().GetActiveReleaseNoAsync(application.Id, cancellationToken);
            if (releaseNo is null)
                continue;
            foreach (var definition in await Applications().GetActiveDefinitionsAsync(application.Id,
                         DefinitionKind.EntryPoint, cancellationToken))
            {
                if (!EntryPointDefinition.TryParse(definition.Content, out var entryPoint, out _)
                    || entryPoint!.Cron is null)
                    continue;
                if (!TryQuartzCron(entryPoint.Cron, out var cron))
                {
                    // A typo'd cron would otherwise never fire and never say why (fail visible).
                    Logger().LogWarning(
                        "Entry Point {EntryPoint} of Application {ApplicationId} has an invalid cron \"{Cron}\".",
                        definition.Key, application.Id, entryPoint.Cron);
                    continue;
                }
                if (!cron.IsSatisfiedBy(fireMinute))
                    continue;
                var startId = DeterministicStartId(
                    $"{application.Id}:{definition.Key}:{fireMinute.ToString("O", CultureInfo.InvariantCulture)}");
                await ReserveScheduledAsync(application.Id, startId, definition.Key, releaseNo.Value,
                    cancellationToken);
            }
        }
    }

    /// <summary>The Entry Point cron is five UTC fields, minute first (Quartz counts seconds
    /// first and wants exactly one of day-of-month/day-of-week, so the other becomes '?').</summary>
    internal static bool TryQuartzCron(string fiveField, out CronExpression cron)
    {
        var fields = fiveField.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length != 5)
        {
            cron = null!;
            return false;
        }
        var dayOfWeek = fields[4] == "*" ? "?" : fields[4];
        var dayOfMonth = fields[4] == "*" ? fields[2] : "?";
        try
        {
            cron = new CronExpression($"0 {fields[0]} {fields[1]} {dayOfMonth} {fields[3]} {dayOfWeek}")
            {
                // The platform's crons are UTC, whatever the host's local zone is.
                TimeZone = TimeZoneInfo.Utc,
            };
            return true;
        }
        catch (FormatException)
        {
            cron = null!;
            return false;
        }
    }

    private async Task StartRowsAsync(Guid applicationId, string sql, CancellationToken cancellationToken)
    {
        var rows = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue(applicationId);
                var pending = new List<(Guid RequesterId, Guid StartId)>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    pending.Add((reader.GetGuid(0), reader.GetGuid(1)));
                return pending;
            });
        foreach (var (requesterId, startId) in rows)
            await StartAsync(applicationId, requesterId, startId, cancellationToken);
    }

    // The single claim (#178): what makes a retry, a second host and the sweep agree.
    private async Task<bool> StartAsync(Guid applicationId, Guid requesterId, Guid startId,
        CancellationToken cancellationToken)
    {
        var claim = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(ReservedToStarting, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(requesterId);
                cmd.Parameters.AddWithValue(startId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return ((string EntryPoint, Guid? RecordId, int ReleaseNo)?)null;
                return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.GetInt32(2));
            });
        if (claim is not { } attempt)
            return false;

        try
        {
            var (instanceId, state, workflowKey) = await CreateInstanceAsync(applicationId, requesterId,
                startId, attempt.EntryPoint, attempt.RecordId, attempt.ReleaseNo, cancellationToken);
            await MarkStartedAsync(applicationId, requesterId, startId, instanceId, state,
                workflowKey, attempt.ReleaseNo, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Logger().LogWarning(error,
                "Entry Point start {StartId} of Application {ApplicationId} failed; the record is kept.",
                startId, applicationId);
            await MarkFailedAsync(applicationId, requesterId, startId, cancellationToken);
            await OpenStartIncidentAsync(applicationId, startId, cancellationToken);
        }
        return true;
    }

    private async Task<(string InstanceId, string State, string WorkflowKey)> CreateInstanceAsync(
        Guid applicationId, Guid requesterId, Guid startId, string entryPointKey, Guid? recordId,
        int releaseNo, CancellationToken cancellationToken)
    {
        var definition = await Applications().GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.EntryPoint, entryPointKey, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Release {releaseNo} has no Entry Point \"{entryPointKey}\".");
        var entryPoint = EntryPointDefinition.Parse(definition.Content);
        // CorrelationId links the Workflow Instance to its record and attempt (#178); the
        // reconcile sweep adopts by it, so a crash after Elsa committed never starts twice.
        // A scheduled start has no record, so its attempt alone identifies it.
        var correlationId = recordId is null ? startId.ToString() : $"{recordId}:{startId}";

        await using var tenant = Tenants().CreateScope(new Tenant
        {
            Id = applicationId.ToString(),
            Name = applicationId.ToString(),
        });
        var store = tenant.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        if (await store.FindAsync(new WorkflowInstanceFilter { CorrelationId = correlationId },
                cancellationToken) is { } adopted)
            return (adopted.Id, adopted.SubStatus.ToString(), entryPoint.WorkflowKey);

        // The exact Elsa Version the Release pins (ADR-0006): a later Release never changes
        // the Workflow a running instance executes.
        var pins = await Applications().GetReleaseWorkflowsAsync(applicationId, releaseNo, cancellationToken);
        var pin = pins.FirstOrDefault(candidate => candidate.DefinitionId == entryPoint.WorkflowKey)
            ?? throw new InvalidOperationException(
                $"Release {releaseNo} pins no Workflow \"{entryPoint.WorkflowKey}\".");
        var handle = WorkflowDefinitionHandle.ByDefinitionVersionId(pin.VersionId);

        var variables = new Dictionary<string, object>
        {
            ["ApplicationId"] = applicationId.ToString(),
            ["ReleaseNo"] = releaseNo,
            ["RequesterId"] = requesterId.ToString(),
        };
        if (recordId is { } linkedRecord)
            variables["RecordId"] = linkedRecord.ToString();
        if (await ManagerDistinguishedNameAsync(requesterId, cancellationToken) is { } managerDn)
            variables["RequesterManagerDn"] = managerDn;

        var runtime = tenant.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync(cancellationToken);
        var started = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = handle,
            CorrelationId = correlationId,
            Input = variables,
            Variables = variables,
        }, cancellationToken);
        return (started.WorkflowInstanceId, started.SubStatus.ToString(), entryPoint.WorkflowKey);
    }

    private async Task MarkStartedAsync(Guid applicationId, Guid requesterId, Guid startId,
        string instanceId, string state, string workflowKey, int releaseNo,
        CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    WITH started AS (
                        UPDATE workflows.workflow_starts
                        SET state = 'Started', instance_id = $4
                        WHERE application_id = $1 AND requester_id = $2 AND start_id = $3
                          AND state = 'Starting'
                        RETURNING record_id
                    )
                    -- A scheduled start has no record; the table's NOT NULL keeps Guid.Empty
                    -- as the explicit "no record" value. The instance's step is the Human Task
                    -- that suspended it (#74), if the Run opened one.
                    INSERT INTO workflows.workflow_instances
                        (application_id, instance_id, definition_key, release_no, started_by, state, record_id,
                         current_step)
                    SELECT $1, $4, $5, $6, $2::text, $7,
                           coalesce(record_id, '00000000-0000-0000-0000-000000000000'::uuid),
                           (SELECT task.name FROM workflows.human_tasks task
                            WHERE task.application_id = $1 AND task.workflow_instance_id = $4
                              AND task.state IN ('Pending', 'Queued', 'Claimed', 'Escalated')
                            ORDER BY task.id LIMIT 1)
                    FROM started
                    ON CONFLICT (application_id, instance_id) DO NOTHING
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(requesterId);
                cmd.Parameters.AddWithValue(startId);
                cmd.Parameters.AddWithValue(instanceId);
                cmd.Parameters.AddWithValue(workflowKey);
                cmd.Parameters.AddWithValue(releaseNo);
                cmd.Parameters.AddWithValue(state);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                // A restart's ledger row learns the instance Elsa created for its start (#74).
                await using (var restart = new NpgsqlCommand(
                    """
                    UPDATE workflows.instance_restarts SET new_instance_id = $4
                    WHERE application_id = $1 AND start_id = $3 AND new_instance_id IS NULL
                    """, conn))
                {
                    restart.Parameters.AddWithValue(applicationId);
                    restart.Parameters.AddWithValue(requesterId);
                    restart.Parameters.AddWithValue(startId);
                    restart.Parameters.AddWithValue(instanceId);
                    await restart.ExecuteNonQueryAsync(cancellationToken);
                }
                return true;
            });

    private async Task OpenStartIncidentAsync(Guid applicationId, Guid startId,
        CancellationToken cancellationToken)
    {
        IIncidents? incidents;
        try { incidents = services.GetService<IIncidents>(); }
        catch (InvalidOperationException) { return; }
        if (incidents is null) return;
        try
        {
            await incidents.OpenAsync(applicationId, new IncidentSource(
                "start_failed", $"start:{startId}", null, null, null, 1,
                "start_failed", "start_failed"), cancellationToken);
        }
        catch (Exception incidentError) when (incidentError is not OperationCanceledException)
        {
            Logger().LogWarning(incidentError,
                "Could not open the start_failed Incident for {StartId}.", startId);
        }
    }

    private Task MarkFailedAsync(Guid applicationId, Guid requesterId, Guid startId,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    UPDATE workflows.workflow_starts SET state = 'Failed'
                    WHERE application_id = $1 AND requester_id = $2 AND start_id = $3
                      AND state = 'Starting'
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(requesterId);
                cmd.Parameters.AddWithValue(startId);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                return true;
            });

    /// <summary>The caller's row for this startId, or null when this call reserved it. The
    /// INSERT waits for a concurrent same-key transaction, so the row it loses to is final
    /// (record link included) and its result is the one returned.</summary>
    private static async Task<StartOutcome?> ClaimReservedRowAsync(ApplicationTransaction scope,
        Guid applicationId, Guid requesterId, Guid startId, string key, int releaseNo,
        CancellationToken cancellationToken)
    {
        var inserted = false;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO workflows.workflow_starts
                (application_id, requester_id, start_id, entry_point, release_no, state)
            VALUES ($1, $2, $3, $4, $5, 'Reserved')
            ON CONFLICT (application_id, requester_id, start_id) DO NOTHING
            RETURNING record_id
            """, scope.Connection, scope.Transaction))
        {
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(requesterId);
            insert.Parameters.AddWithValue(startId);
            insert.Parameters.AddWithValue(key);
            insert.Parameters.AddWithValue(releaseNo);
            // A returned row (even with a null record_id) is this call's win; no row means a
            // concurrent same-key transaction committed first, and the INSERT waited for it.
            await using var row = await insert.ExecuteReaderAsync(cancellationToken);
            inserted = await row.ReadAsync(cancellationToken);
        }
        if (inserted)
            return null;

        await using var existing = new NpgsqlCommand(
            """
            SELECT record_id FROM workflows.workflow_starts
            WHERE application_id = $1 AND requester_id = $2 AND start_id = $3
            """, scope.Connection, scope.Transaction);
        existing.Parameters.AddWithValue(applicationId);
        existing.Parameters.AddWithValue(requesterId);
        existing.Parameters.AddWithValue(startId);
        if (await existing.ExecuteScalarAsync(cancellationToken) is Guid recorded)
            return new StartOutcome(startId, recorded);
        throw new EntryPointStartRefusedException(StartRefusal.Invalid,
            [new RecordError("$", "The start is incomplete.")]);
    }

    private async Task ReserveScheduledAsync(Guid applicationId, Guid startId, string key, int releaseNo,
        CancellationToken cancellationToken)
    {
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.workflow_starts
                        (application_id, requester_id, start_id, entry_point, release_no, state)
                    VALUES ($1, $2, $3, $4, $5, 'Reserved')
                    ON CONFLICT (application_id, requester_id, start_id) DO NOTHING
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(Guid.Empty);
                cmd.Parameters.AddWithValue(startId);
                cmd.Parameters.AddWithValue(key);
                cmd.Parameters.AddWithValue(releaseNo);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                return true;
            });
    }

    // The raw DN the requester's manager claim carries (#166). A directory that is not
    // configured or is down must not block a start: the step escalates instead.
    private async Task<string?> ManagerDistinguishedNameAsync(Guid requesterId,
        CancellationToken cancellationToken)
    {
        if (requesterId == Guid.Empty)
            return null;
        try
        {
            return services.GetService<IDirectory>() is { } directory
                ? await directory.FindManagerDistinguishedNameAsync(requesterId, cancellationToken)
                : null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Logger().LogWarning(error,
                "The directory lookup for the start requester failed; the task will escalate.");
            return null;
        }
    }

    /// <summary>A UUIDv5 of the platform namespace and the fire time, so both hosts compute
    /// the same startId for one cron fire.</summary>
    internal static Guid DeterministicStartId(string name)
    {
        // The RFC 4122 URL namespace: any fixed namespace makes the value stable across hosts.
        var namespaceBytes = Guid.Parse("6ba7b811-9dad-11d1-80b4-00c04fd430c8").ToByteArray();
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(namespaceBytes, 0, 4);
            Array.Reverse(namespaceBytes, 4, 2);
            Array.Reverse(namespaceBytes, 6, 2);
        }
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        namespaceBytes.CopyTo(input, 0);
        nameBytes.CopyTo(input, namespaceBytes.Length);
        var hash = SHA1.HashData(input);
        var startId = new byte[16];
        Array.Copy(hash, startId, 16);
        startId[6] = (byte)((startId[6] & 0x0F) | 0x50);
        startId[8] = (byte)((startId[8] & 0x3F) | 0x80);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(startId, 0, 4);
            Array.Reverse(startId, 4, 2);
            Array.Reverse(startId, 6, 2);
        }
        return new Guid(startId);
    }

    // #163 / ADR-0056: a new start is refused when the target Workflow uses an Activity from a
    // plugin this Application has not enabled. Running instances keep their registered Activity.
    private async Task EnsurePluginsEnabledAsync(Guid applicationId, int releaseNo, string workflowKey,
        CancellationToken cancellationToken)
    {
        if (plugins is null)
            return;
        var pin = (await Applications().GetReleaseWorkflowsAsync(applicationId, releaseNo, cancellationToken))
            .FirstOrDefault(candidate => candidate.DefinitionId == workflowKey);
        if (pin is null)
            return;
        var content = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT "StringData" FROM "Elsa"."WorkflowDefinitions"
                    WHERE "TenantId" = $1 AND "Id" = $2
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId.ToString());
                cmd.Parameters.AddWithValue(pin.VersionId);
                return await cmd.ExecuteScalarAsync(cancellationToken) as string;
            });
        if (string.IsNullOrWhiteSpace(content))
            return;
        var enabled = (await Applications().GetEnabledPluginsAsync(applicationId, cancellationToken))
            .Select(plugin => plugin.PluginId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var activityType in PluginActivities.TypesIn(content))
        {
            if (plugins.TryGetPlugin(activityType, out var plugin)
                && !enabled.Contains(plugin.Manifest.Id))
                throw new PluginDisabledException(plugin.Manifest.Id);
        }
    }

    private static EntryPointStartRefusedException Invalid(params RecordError[] errors) =>
        new(StartRefusal.Invalid, errors);

    private IRecords Records() => records ?? throw new InvalidOperationException(
        "The Records module is required to start an Entry Point (ADR-0001).");

    private IApplications Applications() => applications ?? throw new InvalidOperationException(
        "The Applications module is required to read an Entry Point's Release (ADR-0006).");

    private IAccess Access() => access ?? throw new InvalidOperationException(
        "The Access module is required to authorize an Entry Point start (ADR-0047).");

    private IPartnerScope PartnerResolver() => partnerScope ?? throw new InvalidOperationException(
        "The Access module is required to resolve the caller's Partner scope (ADR-0022).");

    private ITenantScopeFactory Tenants() => services.GetService<ITenantScopeFactory>()
        ?? throw new InvalidOperationException(
            "Elsa's tenant scope is required to start a Workflow (ADR-0006); only a host with the engine starts one.");

    private ILogger Logger() => services.GetService<ILogger<EntryPointStarts>>()
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<EntryPointStarts>.Instance;

    private string ConnectionString() => resolved ??= connectionString();

    private string AppConnectionString() => appConnectionString?.Invoke()
        ?? throw new InvalidOperationException(
            "Applications:AppConnectionString is required to commit a start's record and row together (ADR-0053).");
}

/// <summary>The worker's cron dispatcher (#178): one clustered Quartz job, disallowed from
/// running twice at once, asks each Application's Entry Points whether this minute is theirs.</summary>
[DisallowConcurrentExecution]
public sealed class EntryPointScheduleJob(IEntryPointSchedule schedule) : IJob
{
    public Task Execute(IJobExecutionContext context) =>
        schedule.FireAsync(context.ScheduledFireTimeUtc ?? DateTimeOffset.UtcNow,
            context.CancellationToken);
}

