using System.Text.Json.Nodes;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using EgxGenesis.Rules;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

/// <summary>The tagged fields of one Business Record (#249): the values the Workflow
/// branches on, plus the revision its next Update writes against.</summary>
public sealed record RecordRead(Guid Id, int Revision, JsonObject Fields);

/// <summary>The outcome of one Update Record write (#249).</summary>
public sealed record RecordWrite(Guid Id, int Revision);

/// <summary>A Workflow's own path to one Business Record (ADR-0001, ADR-0047): it reads
/// and writes through Records as <c>workflow:&lt;definitionKey&gt;</c>, never touching the
/// record tables, and one (instance, activity) writes once (#249).</summary>
public interface IRecordActivities
{
    /// <summary>One Business Record's tagged fields, restricted to <paramref name="fields"/>
    /// when it names any, under the pinned Release's Data Model.</summary>
    Task<RecordRead> ReadAsync(Guid applicationId, int releaseNo, string definitionKey, string entity,
        Guid recordId, IReadOnlyCollection<string> fields, CancellationToken cancellationToken = default);

    /// <summary>Writes the tagged fields through Records with the revision check; the outcome
    /// row commits with the record change and its audit row.</summary>
    Task<RecordWrite> WriteAsync(Guid applicationId, int releaseNo, string definitionKey, string instanceId,
        string activityId, string entity, Guid recordId, int revision,
        IReadOnlyDictionary<string, string> taggedData, CancellationToken cancellationToken = default);
}

/// <summary>A Record Activity write is refused (a permission, an owner or a stale record):
/// Elsa records an Incident and neither the record nor the audit changes (#249).</summary>
public sealed class WorkflowRecordRefusedException(string message) : Exception(message);

internal sealed class RecordActivities(Func<string> connectionString, IRecords records, IApplications applications)
    : IRecordActivities
{
    public async Task<RecordRead> ReadAsync(Guid applicationId, int releaseNo, string definitionKey,
        string entity, Guid recordId, IReadOnlyCollection<string> fields, CancellationToken cancellationToken = default)
    {
        var model = await ModelAsync(applicationId, releaseNo, entity, cancellationToken);
        var actor = WorkflowActor.For(definitionKey);
        var read = await records.GetAsync(applicationId, actor, [], entity, recordId, cancellationToken);
        if (read.Outcome != RecordOutcome.Ok || read.Record is not { } record)
            throw new WorkflowRecordRefusedException(read.Outcome == RecordOutcome.Denied
                ? $"""{WorkflowActor.Name(definitionKey)} may not read {entity} "{recordId}" in Application {applicationId}."""
                : $"""{entity} "{recordId}" is not readable in Application {applicationId} ({read.Outcome}).""");

        // Only the fields the Activity names, and only those the actor could read.
        var wanted = fields.Where(field => !string.IsNullOrWhiteSpace(field))
            .ToHashSet(StringComparer.Ordinal);
        var tagged = new JsonObject();
        foreach (var field in model.Fields)
        {
            if (wanted.Count > 0 && !wanted.Contains(field.Name))
                continue;
            if (!record.Data.TryGetPropertyValue(field.Name, out var value)
                || RecordRuleValues.ToTagged(field, value) is not { } json)
                continue;
            tagged[field.Name] = json;
        }
        return new RecordRead(record.Id, record.Revision, tagged);
    }

    public async Task<RecordWrite> WriteAsync(Guid applicationId, int releaseNo, string definitionKey,
        string instanceId, string activityId, string entity, Guid recordId, int revision,
        IReadOnlyDictionary<string, string> taggedData, CancellationToken cancellationToken = default)
    {
        var model = await ModelAsync(applicationId, releaseNo, entity, cancellationToken);
        var data = new JsonObject();
        foreach (var (name, tagged) in taggedData)
        {
            var field = model.Fields.FirstOrDefault(candidate => candidate.Name == name)
                ?? throw new WorkflowRecordRefusedException(
                    $"\"{name}\" is not a field of Entity \"{entity}\" in Release {releaseNo}.");
            data[name] = RecordRuleValues.ToStored(field,
                RuleValues.Parse(JsonNode.Parse(tagged)));
        }

        var actor = WorkflowActor.For(definitionKey);
        // egx_workflows owns the outcome row; Records switches to egx_records for the record
        // and its audit row inside this same transaction (ADR-0053, #220).
        await using var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_workflows",
            applicationId, actor, PartnerScope.Internal, cancellationToken);
        await EnsureOwnerAsync(scope, applicationId, instanceId, recordId, cancellationToken);
        if (await StoredAsync(scope, applicationId, instanceId, activityId, cancellationToken) is { } stored)
            return stored;

        var written = await records.UpdateAsync(applicationId, actor, [], entity, recordId, revision,
            data.ToJsonString(), model.Version, formContent: null, tx: scope,
            cancellationToken: cancellationToken, auditPath: "workflow");
        if (written.Outcome == RecordOutcome.StaleRevision)
        {
            // One retry: a first Record Activity without a Get reads revision 0, and a
            // concurrent write after the read is worth one fresh attempt, never a loop.
            var current = await records.GetAsync(applicationId, actor, [], entity, recordId, cancellationToken);
            if (current.Record is not { } record)
                throw new WorkflowRecordRefusedException(
                    $"""{entity} "{recordId}" is not readable while writing ({current.Outcome}) as {WorkflowActor.Name(definitionKey)}.""");
            written = await records.UpdateAsync(applicationId, actor, [], entity, recordId, record.Revision,
                data.ToJsonString(), model.Version, formContent: null, tx: scope,
                cancellationToken: cancellationToken, auditPath: "workflow");
        }
        if (written.Outcome != RecordOutcome.Ok || written.Record is not { } updated)
            throw new WorkflowRecordRefusedException(
                Refusal(written, entity, recordId, WorkflowActor.Name(definitionKey)));

        var outcome = new RecordWrite(recordId, updated.Revision);
        scope.SetRole("egx_workflows");
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO workflows.record_write_outcomes
                (application_id, instance_id, activity_id, record_id, revision, data)
            VALUES ($1, $2, $3, $4, $5, $6::jsonb)
            ON CONFLICT DO NOTHING
            """, scope.Connection, scope.Transaction);
        insert.Parameters.AddWithValue(applicationId);
        insert.Parameters.AddWithValue(instanceId);
        insert.Parameters.AddWithValue(activityId);
        insert.Parameters.AddWithValue(recordId);
        insert.Parameters.AddWithValue(outcome.Revision);
        insert.Parameters.AddWithValue(updated.Data.ToJsonString());
        if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            // A concurrent replay won the race; returning rolls this transaction back, so
            // its outcome row and the redundant update never land.
            return await StoredAsync(scope, applicationId, instanceId, activityId, cancellationToken)
                ?? throw new WorkflowRecordRefusedException("The Record write outcome could not be read.");
        }
        await scope.Transaction.CommitAsync(cancellationToken);
        return outcome;
    }

    // A Workflow writes only its own record, and only while it runs (#176, #249): a record
    // another instance owns, or one whose instance already finished, is refused.
    private static async Task EnsureOwnerAsync(ApplicationTransaction scope, Guid applicationId,
        string instanceId, Guid recordId, CancellationToken cancellationToken)
    {
        await using var owner = new NpgsqlCommand(
            """
            SELECT instance_id, state FROM workflows.workflow_instances
            WHERE application_id = $1 AND record_id = $2
            """, scope.Connection, scope.Transaction);
        owner.Parameters.AddWithValue(applicationId);
        owner.Parameters.AddWithValue(recordId);
        var rows = new List<(string InstanceId, string State)>();
        await using (var reader = await owner.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetString(0), reader.GetString(1)));
        // shortcut: only an Entry Point start records ownership; a directly started instance
        // (the cluster fixture, Studio's test run) has no row to check.
        if (rows.Count == 0)
            return;
        if (rows.Any(row => row.InstanceId != instanceId))
            throw new WorkflowRecordRefusedException(
                $"The record {recordId} belongs to another Workflow Instance.");
        if (!rows.Any(row => row.State is "Running" or "Suspended"))
            throw new WorkflowRecordRefusedException(
                $"The record {recordId} belongs to a Workflow Instance that is not running.");
    }

    private static async Task<RecordWrite?> StoredAsync(ApplicationTransaction scope, Guid applicationId,
        string instanceId, string activityId, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_workflows");
        await using var stored = new NpgsqlCommand(
            """
            SELECT record_id, revision FROM workflows.record_write_outcomes
            WHERE application_id = $1 AND instance_id = $2 AND activity_id = $3
            """, scope.Connection, scope.Transaction);
        stored.Parameters.AddWithValue(applicationId);
        stored.Parameters.AddWithValue(instanceId);
        stored.Parameters.AddWithValue(activityId);
        await using var reader = await stored.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RecordWrite(reader.GetGuid(0), reader.GetInt32(1))
            : null;
    }

    // The Data Model Version the instance's Release pins (#249, ADR-0006): never the newest.
    private async Task<(int Version, IReadOnlyList<DataModelField> Fields)> ModelAsync(Guid applicationId,
        int releaseNo, string entity, CancellationToken cancellationToken)
    {
        var definition = await applications.GetReleaseDefinitionAsync(applicationId, releaseNo,
            DefinitionKind.DataModel, entity, cancellationToken)
            ?? throw new WorkflowRecordRefusedException(
                $"Release {releaseNo} has no Data Model for Entity \"{entity}\".");
        return (definition.Version, DataModelDefinition.Parse(definition.Content));
    }

    private static string Refusal(RecordWriteResult written, string entity, Guid recordId, string actor) =>
        written.Outcome switch
        {
            RecordOutcome.Denied => $"""{actor} may not write {entity} "{recordId}"."""
                + (written.UnwritableFields is { Count: > 0 } fields
                    ? $" Unwritable fields: {string.Join(", ", fields)}."
                    : ""),
            RecordOutcome.Invalid => $"""The {entity} "{recordId}" write is invalid: """
                + string.Join(" ", (written.Errors ?? []).Select(error => $"{error.Field} {error.Message}".Trim())),
            RecordOutcome.NotFound => $"""{entity} "{recordId}" does not exist in this Application.""",
            RecordOutcome.UnknownEntity => $"""Release has no Data Model for Entity "{entity}".""",
            RecordOutcome.StaleRevision => $"""The {entity} "{recordId}" changed again; the write is refused.""",
            _ => $"""The {entity} "{recordId}" write is refused.""",
        };
}
