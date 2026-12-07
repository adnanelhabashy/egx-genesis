using System.Data;
using System.Data.Common;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes.Disclosure;

// Application-scoped store for the thin Disclosure slice (ADR invariants: application_id
// everywhere, idempotent durable side effects). Raw SQL on purpose: the spike must show
// exactly which statements share each transaction.
internal sealed class DisclosureStore(string connection, Guid applicationId, string host)
{
    public Guid ApplicationId => applicationId;

    public async Task OpenStepAsync(Guid disclosureId, string step)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            update disclosures set state = @state where application_id = @application and id = @disclosure;
            insert into disclosure_events (application_id, disclosure_id, step, host)
            values (@application, @disclosure, @step, @host);
            insert into disclosure_tasks (application_id, disclosure_id, step)
            values (@application, @disclosure, @step)
            on conflict do nothing;
            """);
        command.Parameters.AddWithValue("state", DisclosureSteps.StateForStep(step));
        command.Parameters.AddWithValue("disclosure", disclosureId);
        command.Parameters.AddWithValue("step", step);
        command.Parameters.AddWithValue("host", host);
        await command.ExecuteNonQueryAsync();
    }

    public async Task FinishAsync(Guid disclosureId)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            update disclosures set state = 'Finished' where application_id = @application and id = @disclosure;
            insert into disclosure_events (application_id, disclosure_id, step, host)
            values (@application, @disclosure, 'finished', @host);
            update resume_outbox set state = 'Delivered'
            where application_id = @application and disclosure_id = @disclosure and state in ('Pending', 'Claimed');
            """);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        command.Parameters.AddWithValue("host", host);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The P1 completion transaction: claim the task and queue the resume in one commit.</summary>
    public async Task<bool> CompleteStepAsync(NpgsqlConnection database, NpgsqlTransaction transaction, Guid disclosureId, string step, string user)
    {
        await using (var claim = Command(database, """
            update disclosure_tasks
            set state = 'Completed', completed_by = @user, completed_at = now()
            where application_id = @application and disclosure_id = @disclosure and step = @step and state = 'Pending'
            """, transaction))
        {
            claim.Parameters.AddWithValue("user", user);
            claim.Parameters.AddWithValue("disclosure", disclosureId);
            claim.Parameters.AddWithValue("step", step);
            if (await claim.ExecuteNonQueryAsync() == 0)
                return false;
        }

        await using (var queue = Command(database, """
            insert into resume_outbox (application_id, disclosure_id, step, outcome)
            values (@application, @disclosure, @step, @outcome)
            on conflict do nothing
            """, transaction))
        {
            queue.Parameters.AddWithValue("disclosure", disclosureId);
            queue.Parameters.AddWithValue("step", step);
            queue.Parameters.AddWithValue("outcome", DisclosureSteps.Approve);
            await queue.ExecuteNonQueryAsync();
        }

        return true;
    }

    public async Task<DisclosureRow> ReadDisclosureAsync(Guid disclosureId)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            select disclosure.state, disclosure.workflow_instance_id,
                   task.step,
                   exists (select 1 from resume_outbox outbox
                           where outbox.application_id = disclosure.application_id
                             and outbox.disclosure_id = disclosure.id and outbox.state in ('Pending', 'Claimed'))
            from disclosures disclosure
            left join disclosure_tasks task
              on task.application_id = disclosure.application_id and task.disclosure_id = disclosure.id
             and task.state = 'Pending'
            where disclosure.application_id = @application and disclosure.id = @disclosure
            """);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        await using var rows = await command.ExecuteReaderAsync();
        if (!await rows.ReadAsync())
            throw new KeyNotFoundException($"Disclosure {disclosureId} does not exist.");
        return new(
            rows.GetString(0),
            rows.IsDBNull(1) ? null : rows.GetString(1),
            rows.IsDBNull(2) ? null : rows.GetString(2),
            rows.GetBoolean(3));
    }

    public async Task<string?> ReadTokenUserAsync(string tokenHash)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            select username from api_tokens where token_hash = @token and enabled
            """);
        command.Parameters.AddWithValue("token", tokenHash);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task<bool> HasRoleAsync(string user, string role)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            select 1 from application_membership
            where application_id = @application and username = @user and role = @role
            """);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("role", role);
        return await command.ExecuteScalarAsync() is not null;
    }

    /// <summary>Atomically take the idempotency slot; false means another request owns it.</summary>
    public async Task<bool> TryClaimIdempotencySlotAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, string scope, string step, string user,
        string key, string fingerprint)
    {
        await using var claim = Command(database, """
            insert into step_idempotency (scope, step, caller, idempotency_key, fingerprint)
            values (@scope, @step, @user, @key, @fingerprint)
            on conflict do nothing
            returning fingerprint
            """, transaction);
        claim.Parameters.AddWithValue("scope", scope);
        claim.Parameters.AddWithValue("step", step);
        claim.Parameters.AddWithValue("user", user);
        claim.Parameters.AddWithValue("key", key);
        claim.Parameters.AddWithValue("fingerprint", fingerprint);
        return await claim.ExecuteScalarAsync() is not null;
    }

    public async Task<StoredIdempotency?> ReadIdempotencyAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, string scope, string step, string user, string key)
    {
        await using var read = Command(database, """
            select fingerprint, response_status, response_body from step_idempotency
            where scope = @scope and step = @step and caller = @user and idempotency_key = @key
            """, transaction);
        read.Parameters.AddWithValue("scope", scope);
        read.Parameters.AddWithValue("step", step);
        read.Parameters.AddWithValue("user", user);
        read.Parameters.AddWithValue("key", key);
        await using var rows = await read.ExecuteReaderAsync();
        if (!await rows.ReadAsync())
            return null;
        return new(rows.GetString(0), rows.GetInt32(1), rows.GetString(2));
    }

    public async Task StoreIdempotencyResponseAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, string scope, string step, string user,
        string key, int status, string body)
    {
        await using var store = Command(database, """
            update step_idempotency set response_status = @status, response_body = @body
            where scope = @scope and step = @step and caller = @user and idempotency_key = @key
            """, transaction);
        store.Parameters.AddWithValue("status", status);
        store.Parameters.AddWithValue("body", body);
        store.Parameters.AddWithValue("scope", scope);
        store.Parameters.AddWithValue("step", step);
        store.Parameters.AddWithValue("user", user);
        store.Parameters.AddWithValue("key", key);
        await store.ExecuteNonQueryAsync();
    }

    /// <summary>Claim a batch of pending resumes for this host; the claim commits before any resume runs.</summary>
    public async Task<IReadOnlyList<OutboxRow>> ClaimOutboxBatchAsync()
    {
        await using var database = await OpenAsync();
        await using var transaction = await database.BeginTransactionAsync();
        await using var command = Command(database, """
            update resume_outbox set state = 'Claimed', claimed_at = now()
            where (disclosure_id, step) in (
                select disclosure_id, step from resume_outbox
                where application_id = @application and state = 'Pending'
                order by disclosure_id, step
                for update skip locked
                limit 8)
              and state = 'Pending'
            returning disclosure_id, step, outcome
            """, transaction);
        var claimed = new List<OutboxRow>();
        await using (var rows = await command.ExecuteReaderAsync())
        {
            while (await rows.ReadAsync())
                claimed.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetString(2)));
        }

        await transaction.CommitAsync();
        return claimed;
    }

    /// <summary>A host that died between claim and acknowledgement leaves 'Claimed' rows; a live host reclaims them.</summary>
    public async Task ReclaimStaleClaimsAsync()
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, """
            update resume_outbox set state = 'Pending', claimed_at = null
            where application_id = @application and state = 'Claimed'
              and claimed_at < now() - interval '5 seconds'
            """);
        await command.ExecuteNonQueryAsync();
    }

    public async Task AcknowledgeOutboxAsync(Guid disclosureId, string step) =>
        await ExecuteOutboxAsync(disclosureId, step, """
            update resume_outbox set state = 'Delivered'
            where application_id = @application and disclosure_id = @disclosure and step = @step
              and state in ('Claimed', 'Pending')
            """);

    public async Task RecordOutboxFailureAsync(Guid disclosureId, string step) =>
        await ExecuteOutboxAsync(disclosureId, step, """
            update resume_outbox
            set failed_attempts = failed_attempts + 1,
                state = case when failed_attempts + 1 >= 3 then 'Incident' else 'Pending' end,
                claimed_at = null
            where application_id = @application and disclosure_id = @disclosure and step = @step and state = 'Claimed'
            """);

    private async Task ExecuteOutboxAsync(Guid disclosureId, string step, string sql)
    {
        await using var database = await OpenAsync();
        await using var command = Command(database, sql);
        command.Parameters.AddWithValue("disclosure", disclosureId);
        command.Parameters.AddWithValue("step", step);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<NpgsqlConnection> OpenAsync()
    {
        var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        return database;
    }

    private NpgsqlCommand Command(NpgsqlConnection database, string sql, NpgsqlTransaction? transaction = null)
    {
        var command = new NpgsqlCommand(sql, database) { Transaction = transaction };
        command.Parameters.AddWithValue("application", applicationId);
        return command;
    }
}

internal sealed record DisclosureRow(string State, string? WorkflowInstanceId, string? PendingStep, bool HasPendingOutbox);

internal sealed record OutboxRow(Guid DisclosureId, string Step, string Outcome);

internal sealed record StoredIdempotency(string Fingerprint, int Status, string Body);
