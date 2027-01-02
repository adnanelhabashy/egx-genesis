using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Observability;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Worker;

/// <summary>The outbox worker (ADR-0037, #82): claims pending messages across Applications on
/// the audit connection, records the in-app row and marks the message Sent in one transaction,
/// and sends one plain-text email each only when a relay is configured and the recipient has a
/// directory address. In-app delivery never depends on the relay. A real email failure returns
/// the message to Pending with a growing delay and, at <c>Outbox:MaxAttempts</c>, marks it
/// Failed. Claiming and acknowledging are separate short transactions, so no transaction is
/// held across the external send.</summary>
internal sealed class OutboxWorker(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<OutboxWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(configuration["Outbox:RelayHost"]))
            logger.LogInformation(
                "Outbox email delivery is off: Outbox:RelayHost is not set; in-app notifications still deliver (ADR-0037).");

        var interval = TimeSpan.FromSeconds(configuration.GetValue("Outbox:PollIntervalSeconds", 1));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Outbox iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One claim, send and acknowledge pass. Exposed so tests run it deterministically.</summary>
    internal async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var batch = await ClaimAsync(cancellationToken);
        if (batch.Count == 0)
        {
            // T16: sealed approval deliveries whose token expired/was withdrawn (for example
            // after a terminal no-relay failure) are failed and wiped even with nothing claimed.
            await PurgeExpiredApprovalDeliveriesAsync(cancellationToken);
            await UpdateBacklogMetricsAsync(cancellationToken);
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<IRelaySender>();
        var directory = scope.ServiceProvider.GetRequiredService<IDirectory>();
        var preferences = scope.ServiceProvider.GetService<IUserPreferencesStore>();
        var relayConfigured = !string.IsNullOrWhiteSpace(configuration["Outbox:RelayHost"]);
        var loggedNoEmailKinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in batch)
        {
            try
            {
                var values = PayloadStrings(message.Payload);
                if (!Guid.TryParse(values.GetValueOrDefault("userId"), out var userId))
                {
                    await FailAsync(message.Id, "the payload names no user", cancellationToken);
                    continue;
                }

                // The Admin-designed approval email (T11): a sealed delivery row holds the
                // rendered mail and the single-use URL; sending wipes it in the acknowledge
                // transaction, so the token never persists in clear text.
                if (message.Kind == EmailDesigner.ApprovalKind)
                {
                    // Tests construct the worker without a DI secret store; the configuration
                    // fallback covers that the same way production's ConfigurationSecretStore does.
                    var secrets = scope.ServiceProvider.GetService<ISecretStore>()
                        ?? new ConfigurationSecretStore(configuration);
                    await SendApprovalAsync(message.Id, message.ApplicationId, userId, values, sender,
                        directory, relayConfigured, secrets, cancellationToken);
                    continue;
                }

                // Email is a second channel: no relay, or no directory address, leaves the
                // in-app row as the whole delivery rather than failing the message (ADR-0037).
                if (relayConfigured)
                {
                    var to = await directory.FindEmailByIdAsync(userId, cancellationToken);
                    if (string.IsNullOrWhiteSpace(to))
                    {
                        if (loggedNoEmailKinds.Add(message.Kind))
                            logger.LogInformation(
                                "Outbox email skipped for {Kind}: the recipient has no directory email; the in-app notification still delivers.",
                                message.Kind);
                    }
                    else
                    {
                        var language = await LanguageAsync(preferences, userId, values, cancellationToken);
                        var text = NotificationTemplates.Render(message.Kind, language, values);
                        var link = Link(values);
                        // Plain text, no HTML and no attachments: a short message and a link that
                        // requires a login (ADR-0037).
                        await sender.SendAsync(new RelayEmail(to, text, $"{text}\n\n{link}"), cancellationToken);
                    }
                }

                await DeliverAsync(message, values, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Outbox message {MessageId} failed to send; it retries.", message.Id);
                await RetryAsync(message.Id, cancellationToken);
            }
        }
        await PurgeExpiredApprovalDeliveriesAsync(cancellationToken);
        await UpdateBacklogMetricsAsync(cancellationToken);
        return batch.Count;
    }

    private async Task SendApprovalAsync(Guid messageId, Guid applicationId, Guid userId,
        IReadOnlyDictionary<string, string> values, IRelaySender sender, IDirectory directory,
        bool relayConfigured, ISecretStore secrets, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(values.GetValueOrDefault("deliveryId"), out var deliveryId))
        {
            await FailAsync(messageId, "the payload names no delivery", cancellationToken);
            return;
        }
        var deliveries = new ApprovalEmailDeliveries(
            () => configuration["Audit:ConnectionString"]
                ?? throw new InvalidOperationException("Audit:ConnectionString is required for the outbox (ADR-0037)."),
            secrets, configuration["EmailDesigner:DeliveryKeySecret"] ?? "EmailDesigner:DeliveryKey");
        var mail = await deliveries.ReadPendingAsync(deliveryId, cancellationToken);
        if (mail is null)
        {
            await FailApprovalAsync(messageId, deliveryId,
                "the delivery is missing or not pending", cancellationToken);
            return;
        }

        if (!relayConfigured)
        {
            // The approval email is the ONLY channel for an email-only approver: unlike the
            // in-app kinds it must never acknowledge as Sent without delivery, or the sealed
            // link would be wiped and nothing usable would remain (T17). Fail terminally with
            // a clear reason; the delivery row stays Pending and sealed so T9's reissue can
            // recover it once a relay exists.
            await FailAsync(messageId,
                "no email relay is configured; the approval email was not sent", cancellationToken);
            return;
        }

        var to = await directory.FindEmailByIdAsync(userId, cancellationToken);
        if (string.IsNullOrWhiteSpace(to))
        {
            await FailApprovalAsync(messageId, deliveryId,
                "the recipient has no directory email", cancellationToken);
            return;
        }
        var enrollment = mail.Purpose == "enrollment";
        var subject = enrollment
            ? (mail.Language == "ar" ? EmailDesigner.EnrollmentSubjectAr : EmailDesigner.EnrollmentSubjectEn)
            : (mail.Language == "ar" ? EmailDesigner.ApprovalSubjectAr : EmailDesigner.ApprovalSubjectEn);
        var email = new RelayEmail(to, subject, mail.Text, mail.Html, mail.Images);
        // T23 (T21 item 7): lock and revalidate the token + delivery, send, and mark sent in
        // one transaction. A concurrent reissue/withdrawal waits on the token row, so a
        // withdrawn link can never be sent as current; if it won first, nothing is sent.
        var sent = await WorkerScopeAsync(async conn =>
        {
            if (!await deliveries.LockForSendAsync(conn, deliveryId, userId, mail.TokenId,
                    mail.Purpose, mail.SetupRevision, cancellationToken))
            {
                await deliveries.FailSendAsync(messageId, deliveryId, conn, cancellationToken);
                return false;
            }
            await sender.SendAsync(email, cancellationToken);
            await deliveries.MarkSentAsync(messageId, applicationId, userId, deliveryId, conn,
                cancellationToken, mail.Purpose);
            return true;
        }, cancellationToken);
        if (!sent)
            logger.LogWarning("Outbox message {MessageId} failed: {Reason}.", messageId,
                "the approval link is no longer active");
    }

    private Task UpdateBacklogMetricsAsync(CancellationToken cancellationToken) =>
        WorkerScopeAsync(async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT count(*),
                       coalesce(extract(epoch FROM now() - min(created_at)), 0)::double precision
                FROM audit.outbox_messages
                WHERE state IN ('Pending', 'Claimed')
                """, conn);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                PlatformMetrics.SetOutboxBacklog(reader.GetInt64(0), reader.GetDouble(1));
            return 0;
        }, cancellationToken);

    private async Task<IReadOnlyList<ClaimedMessage>> ClaimAsync(CancellationToken cancellationToken)
    {
        var batchSize = Math.Clamp(configuration.GetValue("Outbox:BatchSize", 50), 1, 500);
        var staleSeconds = Math.Max(1, configuration.GetValue("Outbox:StaleClaimSeconds", 300));
        return await WorkerScopeAsync(async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                WITH claimed AS (
                    UPDATE audit.outbox_messages message
                    SET state = 'Claimed', claimed_at = now()
                    WHERE message.id IN (
                        SELECT id FROM audit.outbox_messages
                        WHERE (state = 'Pending'
                               AND (claimed_at IS NULL
                                    OR claimed_at < now() - make_interval(
                                        secs => least(300, power(2, attempts)::int))))
                           OR (state = 'Claimed'
                               AND claimed_at < now() - make_interval(secs => $2))
                        ORDER BY created_at
                        LIMIT $1
                        FOR UPDATE SKIP LOCKED)
                    RETURNING message.id, message.application_id, message.kind, message.payload::text
                )
                SELECT id, application_id, kind, payload::text FROM claimed
                """, conn);
            cmd.Parameters.AddWithValue(batchSize);
            cmd.Parameters.AddWithValue(staleSeconds);
            var messages = new List<ClaimedMessage>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                using var payload = JsonDocument.Parse(reader.GetString(3));
                messages.Add(new ClaimedMessage(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), payload.RootElement.Clone()));
            }
            return (IReadOnlyList<ClaimedMessage>)messages;
        }, cancellationToken);
    }

    private Task DeliverAsync(ClaimedMessage message, IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken) =>
        WorkerScopeAsync(async conn =>
        {
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO audit.notifications
                    (application_id, user_id, outbox_message_id, kind, message_ar, message_en, link)
                VALUES ($1, $2, $3, $4, $5, $6, $7)
                """, conn))
            {
                insert.Parameters.AddWithValue(message.ApplicationId);
                insert.Parameters.AddWithValue(Guid.Parse(values.GetValueOrDefault("userId")!));
                insert.Parameters.AddWithValue(message.Id);
                insert.Parameters.AddWithValue(message.Kind);
                insert.Parameters.AddWithValue(NotificationTemplates.Render(message.Kind, "ar", values));
                insert.Parameters.AddWithValue(NotificationTemplates.Render(message.Kind, "en", values));
                insert.Parameters.AddWithValue(Link(values));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var sent = new NpgsqlCommand(
                "UPDATE audit.outbox_messages SET state = 'Sent', sent_at = now(), claimed_at = NULL WHERE id = $1",
                conn);
            sent.Parameters.AddWithValue(message.Id);
            await sent.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);

    private Task FailApprovalAsync(Guid messageId, Guid deliveryId, string reason,
        CancellationToken cancellationToken) =>
        WorkerScopeAsync(async conn =>
        {
            // A permanently undeliverable approval email must not leave its sealed link Pending:
            // fail and wipe the delivery in the same transaction as the outbox message.
            logger.LogWarning("Outbox message {MessageId} failed: {Reason}.", messageId, reason);
            await using (var wipe = new NpgsqlCommand(
                """
                UPDATE email.email_deliveries
                SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                    images_cipher = NULL
                WHERE id = $1 AND state = 'Pending'
                """, conn))
            {
                wipe.Parameters.AddWithValue(deliveryId);
                await wipe.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var cmd = new NpgsqlCommand(
                "UPDATE audit.outbox_messages SET state = 'Failed', attempts = attempts + 1, claimed_at = NULL WHERE id = $1",
                conn);
            cmd.Parameters.AddWithValue(messageId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);

    private Task PurgeExpiredApprovalDeliveriesAsync(CancellationToken cancellationToken) =>
        WorkerScopeAsync(async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE email.email_deliveries d
                SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                    images_cipher = NULL
                WHERE d.state = 'Pending'
                  AND (
                    (d.purpose = 'approval' AND d.token_id IS NOT NULL
                     AND NOT EXISTS (
                       SELECT 1 FROM email.approval_tokens t
                       WHERE t.id = d.token_id AND t.consumed_at IS NULL
                         AND t.invalidated_at IS NULL AND t.expires_at > clock_timestamp()))
                    OR (d.purpose = 'approval' AND d.token_id IS NULL
                        AND d.created_at <= clock_timestamp() - interval '72 hours')
                    OR (d.purpose = 'enrollment'
                        AND NOT EXISTS (
                          SELECT 1 FROM email.approver_totp_credentials c
                          WHERE c.user_id = d.user_id
                            AND c.enrollment_revision = d.setup_revision
                            AND c.setup_hash IS NOT NULL
                            AND c.setup_expires_at > clock_timestamp()
                            AND c.pending_secret_cipher IS NULL
                            AND c.confirmed_at IS NULL AND c.secret_cipher IS NULL))
                  )
                """, conn);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);

    private Task FailAsync(Guid id, string reason, CancellationToken cancellationToken) =>
        WorkerScopeAsync(async conn =>
        {
            // Nothing was sent, so this is a permanent failure, not a retry.
            logger.LogWarning("Outbox message {MessageId} failed: {Reason}.", id, reason);
            await using var cmd = new NpgsqlCommand(
                "UPDATE audit.outbox_messages SET state = 'Failed', attempts = attempts + 1, claimed_at = NULL WHERE id = $1",
                conn);
            cmd.Parameters.AddWithValue(id);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);

    private Task RetryAsync(Guid id, CancellationToken cancellationToken)
    {
        var maxAttempts = Math.Max(1, configuration.GetValue("Outbox:MaxAttempts", 5));
        return WorkerScopeAsync(async conn =>
        {
            // claimed_at keeps the failure time: the claim query delays the next attempt by
            // min(300, 2^attempts) seconds from it.
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE audit.outbox_messages
                SET state = CASE WHEN attempts + 1 >= $2 THEN 'Failed' ELSE 'Pending' END,
                    attempts = attempts + 1,
                    claimed_at = now()
                WHERE id = $1
                """, conn);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(maxAttempts);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private async Task<T> WorkerScopeAsync<T>(
        Func<NpgsqlConnection, Task<T>> work, CancellationToken cancellationToken)
    {
        var connectionString = configuration["Audit:ConnectionString"]
            ?? throw new InvalidOperationException("Audit:ConnectionString is required for the outbox (ADR-0037).");
        return await ApplicationScope.RunAsync(connectionString, null, null, PartnerScope.Internal, async conn =>
        {
            // The worker's claim and acknowledgement cross Applications deliberately, and only
            // with this setting and no Application scope (docker/postgres/migrations/018_…).
            await using var setting = new NpgsqlCommand(
                "SELECT set_config('app.outbox_worker', 'on', true)", conn);
            await setting.ExecuteNonQueryAsync(cancellationToken);
            return await work(conn);
        });
    }

    // The recipient's stored UI language wins; the enqueue payload's language is the
    // fallback (#82, #180).
    private static async Task<string> LanguageAsync(IUserPreferencesStore? preferences, Guid userId,
        IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        var stored = preferences is null ? null : await preferences.GetLanguageAsync(userId, cancellationToken);
        if (stored is "ar" or "en")
            return stored;
        return string.Equals(values.GetValueOrDefault("language"), "ar", StringComparison.OrdinalIgnoreCase)
            ? "ar" : "en";
    }

    private static string Link(IReadOnlyDictionary<string, string> values) =>
        values.TryGetValue("link", out var link) && !string.IsNullOrWhiteSpace(link) ? link : "/";

    // Only the template's allow-listed fields are read; every other payload key is dropped
    // here, so a record value can never reach the message or the email.
    private static IReadOnlyDictionary<string, string> PayloadStrings(JsonElement payload)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload.ValueKind != JsonValueKind.Object)
            return values;
        foreach (var property in payload.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? "",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => property.Value.GetRawText(),
                _ => "",
            };
        }
        return values;
    }

    private sealed record ClaimedMessage(Guid Id, Guid ApplicationId, string Kind, JsonElement Payload);
}
