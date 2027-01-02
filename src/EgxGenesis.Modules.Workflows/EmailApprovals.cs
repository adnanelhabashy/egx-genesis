using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Email Approval settings snapshotted on the Human Task at creation (ADR-0061):
/// whether the step offers email approval and the token lifetime (default 24 h, max 72 h).</summary>
public sealed record EmailApprovalStepSnapshot(bool Enabled, int TokenHours = EmailApprovalStepSnapshot.DefaultTokenHours)
{
    public const int DefaultTokenHours = 24;
    public const int MaxTokenHours = 72;
    public const int MinTokenHours = 1;
    public static readonly EmailApprovalStepSnapshot Disabled = new(false, 0);
}

internal static class EmailApprovalJson
{
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    public static string Serialize(EmailApprovalStepSnapshot snapshot) =>
        System.Text.Json.JsonSerializer.Serialize(snapshot, Options);

    public static EmailApprovalStepSnapshot Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return EmailApprovalStepSnapshot.Disabled;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("enabled", out var enabled)
                || enabled.ValueKind != System.Text.Json.JsonValueKind.True)
                return EmailApprovalStepSnapshot.Disabled;
            var hours = EmailApprovalStepSnapshot.DefaultTokenHours;
            if (root.TryGetProperty("tokenHours", out var hoursElement)
                && hoursElement.ValueKind == System.Text.Json.JsonValueKind.Number
                && hoursElement.TryGetInt32(out var parsed)
                && parsed is >= EmailApprovalStepSnapshot.MinTokenHours and <= EmailApprovalStepSnapshot.MaxTokenHours)
                hours = parsed;
            return new EmailApprovalStepSnapshot(true, hours);
        }
        catch (System.Text.Json.JsonException)
        {
            return EmailApprovalStepSnapshot.Disabled;
        }
    }
}

/// <summary>The exact source an Email Approval token is bound to (ADR-0061, ADR-0060).</summary>
public sealed record EmailApprovalBinding(Guid RecordId, string Field, Guid AttachmentId,
    string SourceSha256, long MayanDocumentId, long MayanFileId, long MayanVersionId);

public enum EmailApprovalSourceStatus
{
    Ok, TaskNotOpen, ApproverChanged, AssignmentChanged, SourceChanged, NotEnabled, Unavailable,
}

public sealed record EmailApprovalIssueResult(bool Issued, string? ErrorCode = null,
    Guid TokenId = default, Guid ApproverId = default, int Revision = 0,
    DateTimeOffset? ExpiresAt = null, IReadOnlyList<Guid>? Superseded = null);

public sealed record EmailApprovalToken(
    Guid Id, Guid ApplicationId, Guid HumanTaskId, Guid ApproverId, int AssignmentRevision,
    string TokenHash, Guid RecordId, string Field, Guid AttachmentId, string SourceSha256,
    long MayanDocumentId, long MayanFileId, long MayanVersionId,
    DateTimeOffset ExpiresAt, DateTimeOffset? ConsumedAt, string? ConsumedOutcome,
    Guid? ConsumedTicketId, DateTimeOffset? InvalidatedAt, string? InvalidationReason)
{
    public EmailApprovalBinding Binding => new(RecordId, Field, AttachmentId, SourceSha256,
        MayanDocumentId, MayanFileId, MayanVersionId);
}

public sealed record EmailApprovalTicketContext(
    Guid Id, Guid ApplicationId, Guid HumanTaskId, Guid TokenId, string TokenHash,
    Guid ApproverId, int EnrollmentRevision, string CsrfToken, DateTimeOffset ExpiresAt,
    DateTimeOffset? InvalidatedAt, string? InvalidationReason, DateTimeOffset? DecidedAt,
    EmailApprovalToken Token);

public sealed record TotpEnrollment(string Secret, string Uri, int Revision);

/// <summary>The Admin-assisted enrollment start (ADR-0061): the Admin never receives the setup
/// link, the seed or the confirmation code; only the approver's directory email gets the link.</summary>
public sealed record AdminEnrollmentStart(int Revision, DateTimeOffset ExpiresAt, string SetupToken);

/// <summary>The approver's side of Admin-assisted enrollment: the setup link is consumed, the
/// seed stays sealed and pending, and the short confirmation code is shown once for the phone
/// confirmation with the Admin.</summary>
public sealed record SetupConfirmation(TotpConfirmStatus Status, string? ConfirmationCode = null,
    Guid UserId = default, Guid? AdminId = null, Guid ApplicationId = default, int Revision = 0);

public enum TotpConfirmStatus { Confirmed, InvalidCode, NotPending }

public enum TotpVerifyStatus
{
    Ok, InvalidToken, Expired, Consumed, Invalidated, NotEnrolled, Locked, Failed,
}

public sealed record TotpVerifyResult(TotpVerifyStatus Status, Guid? TicketId = null,
    string? TicketSecret = null, string? CsrfToken = null, DateTimeOffset? ExpiresAt = null,
    int FailedCount = 0, bool Replayed = false);

/// <summary>RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30 s step, ±1 step window) over the standard
/// library, plus RFC 4648 base32 for the otpauth URI. No external package.</summary>
public static class Totp
{
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int Window = 1;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private static readonly byte[] Base32Alphabet = Encoding.ASCII.GetBytes(Alphabet);
    private static readonly int[] DecodeMap = BuildDecodeMap();

    public static string NewSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    public static string Base32Encode(byte[] bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) output.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return output.ToString();
    }

    public static byte[] Base32Decode(string value)
    {
        var output = new List<byte>(value.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var character in value.TrimEnd('=').ToUpperInvariant())
        {
            if (character == ' ') continue;
            var index = character < 128 ? DecodeMap[character] : -1;
            if (index < 0) throw new FormatException("Invalid base32 character.");
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return output.ToArray();
    }

    public static string Compute(byte[] secret, long timestep)
    {
        var counter = new byte[8];
        var value = (ulong)timestep;
        for (var i = 7; i >= 0; i--)
        {
            counter[i] = (byte)(value & 0xFF);
            value >>= 8;
        }
        using var hmac = new HMACSHA1(secret);
        var hash = hmac.ComputeHash(counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16)
                     | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Matches a 6-digit code in the ±1 step window and returns its timestep, or null.
    /// Comparison is constant-time.</summary>
    public static long? Verify(byte[] secret, string? code, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var trimmed = code.Trim();
        if (trimmed.Length != Digits || !trimmed.All(char.IsAsciiDigit)) return null;
        var current = now.ToUnixTimeSeconds() / PeriodSeconds;
        var candidate = Encoding.ASCII.GetBytes(trimmed);
        for (var offset = -Window; offset <= Window; offset++)
        {
            var step = current + offset;
            if (step < 0) continue;
            var expected = Encoding.ASCII.GetBytes(Compute(secret, step));
            if (CryptographicOperations.FixedTimeEquals(candidate, expected))
                return step;
        }
        return null;
    }

    private static int[] BuildDecodeMap()
    {
        var map = new int[128];
        Array.Fill(map, -1);
        for (var i = 0; i < Alphabet.Length; i++) map[Alphabet[i]] = i;
        // Lowercase map is handled by ToUpperInvariant; keep table valid for upper-case bytes.
        return map;
    }
}

/// <summary>Stores and verifies the Email Approval token/TOTP/ticket rows. The token row is
/// hash-only; the raw token exists only in the sealed delivery; the TOTP secret is sealed with
/// a key held by reference; ticket and token lookups compare hashes in constant time.</summary>
public sealed class EmailApprovals(Func<string> connectionString, ISecretStore secrets, string totpKeySecret)
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan DefaultTicketLifetime = TimeSpan.FromMinutes(15);

    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));
    public static string NewTicketSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));
    public static string NewCsrfToken() => Base64Url(RandomNumberGenerator.GetBytes(24));

    private const string ConfirmationAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public static string NewConfirmationCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(8);
        return string.Create(8, bytes,
            (span, value) => { for (var i = 0; i < span.Length; i++) span[i] = ConfirmationAlphabet[value[i] % ConfirmationAlphabet.Length]; });
    }

    public static string Hash(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    public static bool FixedHashEquals(string raw, string expectedHash) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Hash(raw)), Encoding.ASCII.GetBytes(expectedHash));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task<byte[]> KeyAsync(CancellationToken cancellationToken)
    {
        var key = Convert.FromBase64String((await secrets.ResolveAsync(totpKeySecret, cancellationToken)).Trim());
        if (key.Length != 32)
            throw new InvalidOperationException("The TOTP key secret must be 32 bytes (base64).");
        return key;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public static async Task<IReadOnlyList<Guid>> SupersedeActiveAsync(NpgsqlConnection connection,
        Guid applicationId, Guid taskId, CancellationToken cancellationToken = default)
    {
        var superseded = new List<Guid>();
        await using (var update = new NpgsqlCommand(
            """
            UPDATE email.approval_tokens
            SET invalidated_at = now(), invalidation_reason = 'reissued'
            WHERE application_id = $1 AND human_task_id = $2
              AND consumed_at IS NULL AND invalidated_at IS NULL
            RETURNING id
            """, connection))
        {
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(taskId);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) superseded.Add(reader.GetGuid(0));
        }
        if (superseded.Count > 0)
            await SuppressDeliveriesAsync(connection, superseded, cancellationToken);
        return superseded;
    }

    private static async Task SuppressDeliveriesAsync(NpgsqlConnection connection,
        IReadOnlyCollection<Guid> tokenIds, CancellationToken cancellationToken)
    {
        await using var deliveries = new NpgsqlCommand(
            """
            UPDATE email.email_deliveries
            SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                images_cipher = NULL
            WHERE token_id = ANY($1) AND state = 'Pending'
            """, connection);
        deliveries.Parameters.AddWithValue(tokenIds.ToArray());
        await deliveries.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasAnyTokenAsync(Guid applicationId, Guid taskId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM email.approval_tokens WHERE application_id = $1 AND human_task_id = $2)",
            connection);
        command.Parameters.AddWithValue(applicationId);
        command.Parameters.AddWithValue(taskId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<Guid> InsertTokenAsync(NpgsqlConnection connection, Guid applicationId, Guid taskId,
        Guid approverId, int assignmentRevision, string tokenHash, EmailApprovalBinding binding,
        DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var tokenId = Guid.NewGuid();
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO email.approval_tokens
                (id, application_id, human_task_id, approver_id, assignment_revision, token_hash,
                 record_id, field, attachment_id, source_sha256, mayan_document_id,
                 mayan_file_id, mayan_version_id, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """, connection);
        insert.Parameters.AddWithValue(tokenId);
        insert.Parameters.AddWithValue(applicationId);
        insert.Parameters.AddWithValue(taskId);
        insert.Parameters.AddWithValue(approverId);
        insert.Parameters.AddWithValue(assignmentRevision);
        insert.Parameters.AddWithValue(tokenHash);
        insert.Parameters.AddWithValue(binding.RecordId);
        insert.Parameters.AddWithValue(binding.Field);
        insert.Parameters.AddWithValue(binding.AttachmentId);
        insert.Parameters.AddWithValue(binding.SourceSha256);
        insert.Parameters.AddWithValue(binding.MayanDocumentId);
        insert.Parameters.AddWithValue(binding.MayanFileId);
        insert.Parameters.AddWithValue(binding.MayanVersionId);
        insert.Parameters.AddWithValue(expiresAt);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return tokenId;
    }

    public async Task<EmailApprovalToken?> FindTokenAsync(string rawToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 128) return null;
        var hash = Hash(rawToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT id, application_id, human_task_id, approver_id, assignment_revision, token_hash,
                   record_id, field, attachment_id, source_sha256, mayan_document_id, mayan_file_id,
                   mayan_version_id, expires_at, consumed_at, consumed_outcome, consumed_ticket_id,
                   invalidated_at, invalidation_reason
            FROM email.approval_tokens WHERE token_hash = $1
            """, connection);
        command.Parameters.AddWithValue(hash);
        return await ReadTokenAsync(command, rawToken, cancellationToken);
    }

    private static async Task<EmailApprovalToken?> ReadTokenAsync(NpgsqlCommand command, string rawToken,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var storedHash = reader.GetString(5);
        if (!FixedHashEquals(rawToken, storedHash)) return null;
        return new EmailApprovalToken(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetInt32(4), storedHash, reader.GetGuid(6), reader.GetString(7),
            reader.GetGuid(8), reader.GetString(9), reader.GetInt64(10), reader.GetInt64(11),
            reader.GetInt64(12), reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetGuid(16),
            reader.IsDBNull(17) ? null : reader.GetFieldValue<DateTimeOffset>(17),
            reader.IsDBNull(18) ? null : reader.GetString(18));
    }

    public async Task InvalidateTokenAsync(Guid tokenId, string reason,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await using (var token = new NpgsqlCommand(
            """
            UPDATE email.approval_tokens
            SET invalidated_at = now(), invalidation_reason = $2
            WHERE id = $1 AND consumed_at IS NULL AND invalidated_at IS NULL
            """, connection, tx))
        {
            token.Parameters.AddWithValue(tokenId);
            token.Parameters.AddWithValue(reason);
            await token.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var tickets = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = now(), invalidation_reason = $2
            WHERE token_id = $1 AND invalidated_at IS NULL
            """, connection, tx))
        {
            tickets.Parameters.AddWithValue(tokenId);
            tickets.Parameters.AddWithValue(reason);
            await tickets.ExecuteNonQueryAsync(cancellationToken);
        }
        await SuppressDeliveriesAsync(connection, [tokenId], cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    /// <summary>Revokes every outstanding token/ticket for one approver and wipes any pending
    /// sealed delivery (used on reset, re-enrollment and seed rotation).</summary>
    public async Task RevokeForApproverAsync(Guid userId, string reason, NpgsqlConnection? connection = null,
        CancellationToken cancellationToken = default)
    {
        await using var own = connection is null ? await OpenAsync(cancellationToken) : null;
        var conn = connection ?? own!;
        var tokenIds = new List<Guid>();
        await using (var tokens = new NpgsqlCommand(
            """
            UPDATE email.approval_tokens
            SET invalidated_at = now(), invalidation_reason = $2
            WHERE approver_id = $1 AND consumed_at IS NULL AND invalidated_at IS NULL
            RETURNING id
            """, conn))
        {
            tokens.Parameters.AddWithValue(userId);
            tokens.Parameters.AddWithValue(reason);
            await using var reader = await tokens.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) tokenIds.Add(reader.GetGuid(0));
        }
        await using (var tickets = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = now(), invalidation_reason = $2
            WHERE approver_id = $1 AND invalidated_at IS NULL
            """, conn))
        {
            tickets.Parameters.AddWithValue(userId);
            tickets.Parameters.AddWithValue(reason);
            await tickets.ExecuteNonQueryAsync(cancellationToken);
        }
        if (tokenIds.Count > 0) await SuppressDeliveriesAsync(conn, tokenIds, cancellationToken);
    }

    public async Task<bool> IsConfirmedAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM email.approver_totp_credentials
                           WHERE user_id = $1 AND confirmed_at IS NOT NULL AND secret_cipher IS NOT NULL)
            """, connection);
        command.Parameters.AddWithValue(userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<int?> CurrentEnrollmentRevisionAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT enrollment_revision FROM email.approver_totp_credentials
            WHERE user_id = $1 AND confirmed_at IS NOT NULL AND secret_cipher IS NOT NULL
            """, connection);
        command.Parameters.AddWithValue(userId);
        return await command.ExecuteScalarAsync(cancellationToken) is int revision ? revision : null;
    }

    public async Task<TotpEnrollment> StartEnrollmentAsync(Guid userId, Guid applicationId,
        CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null,
        string? clientSecret = null)
    {
        var secret = string.IsNullOrWhiteSpace(clientSecret)
            ? Totp.NewSecret()
            : clientSecret.Trim().ToUpperInvariant();
        var key = await KeyAsync(cancellationToken);
        var sealedSecret = Sealed.Seal(key, secret);
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        int revision;
        await using (var upsert = new NpgsqlCommand(
            """
            INSERT INTO email.approver_totp_credentials
                (user_id, secret_cipher, enrollment_revision, confirmed_at, last_timestep,
                 failed_count, locked_until, updated_at)
            VALUES ($1, $2, 1, NULL, NULL, 0, NULL, now())
            ON CONFLICT (user_id) DO UPDATE
            SET secret_cipher = EXCLUDED.secret_cipher, confirmed_at = NULL,
                enrollment_revision = email.approver_totp_credentials.enrollment_revision + 1,
                last_timestep = NULL, failed_count = 0, locked_until = NULL, updated_at = now(),
                setup_hash = NULL, setup_expires_at = NULL, setup_admin_id = NULL,
                setup_application_id = NULL, pending_secret_cipher = NULL,
                activation_code_hash = NULL, activation_expires_at = NULL,
                handoff_hash = NULL, handoff_expires_at = NULL, handoff_admin_id = NULL,
                handoff_application_id = NULL
            RETURNING enrollment_revision
            """, connection, tx))
        {
            upsert.Parameters.AddWithValue(userId);
            upsert.Parameters.AddWithValue(sealedSecret);
            revision = (int)(await upsert.ExecuteScalarAsync(cancellationToken))!;
        }
        await RevokeForApproverAsync(userId, "re_enrollment", connection, cancellationToken);
        if (audit is not null) await audit(connection, tx);
        await tx.CommitAsync(cancellationToken);
        var issuer = Uri.EscapeDataString("EGX Genesis");
        var account = Uri.EscapeDataString(userId.ToString());
        var uri = $"otpauth://totp/{issuer}:{account}?secret={secret}&issuer={issuer}"
                  + "&algorithm=SHA1&digits=6&period=30";
        return new TotpEnrollment(secret, uri, revision);
    }

    /// <summary>T23 (ADR-0061) Admin-assisted enrollment, step 1: reset to a pending enrollment
    /// with NO seed, issue a single-use expiring setup token for the approver's directory email
    /// and clear any prior pending setup link/delivery. Caller owns the transaction and audit.</summary>
    public async Task<AdminEnrollmentStart> StartAdminEnrollmentTxAsync(NpgsqlConnection connection,
        NpgsqlTransaction tx, Guid userId, Guid applicationId, Guid adminId,
        CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null)
    {
        var setupToken = NewToken();
        var setupHash = Hash(setupToken);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(24);
        int revision;
        await using (var upsert = new NpgsqlCommand(
            """
            INSERT INTO email.approver_totp_credentials
                (user_id, secret_cipher, enrollment_revision, confirmed_at, last_timestep,
                 failed_count, locked_until, updated_at, setup_hash, setup_expires_at,
                 setup_admin_id, setup_application_id)
            VALUES ($1, NULL, 1, NULL, NULL, 0, NULL, now(), $2, $3, $4, $5)
            ON CONFLICT (user_id) DO UPDATE
            SET secret_cipher = NULL, confirmed_at = NULL,
                enrollment_revision = email.approver_totp_credentials.enrollment_revision + 1,
                last_timestep = NULL, failed_count = 0, locked_until = NULL, updated_at = now(),
                setup_hash = EXCLUDED.setup_hash, setup_expires_at = EXCLUDED.setup_expires_at,
                setup_admin_id = EXCLUDED.setup_admin_id,
                setup_application_id = EXCLUDED.setup_application_id,
                pending_secret_cipher = NULL, activation_code_hash = NULL,
                activation_expires_at = NULL,
                handoff_hash = NULL, handoff_expires_at = NULL, handoff_admin_id = NULL,
                handoff_application_id = NULL
            RETURNING enrollment_revision
            """, connection, tx))
        {
            upsert.Parameters.AddWithValue(userId);
            upsert.Parameters.AddWithValue(setupHash);
            upsert.Parameters.AddWithValue(expiresAt);
            upsert.Parameters.AddWithValue(adminId);
            upsert.Parameters.AddWithValue(applicationId);
            revision = (int)(await upsert.ExecuteScalarAsync(cancellationToken))!;
        }
        await RevokeForApproverAsync(userId, "re_enrollment", connection, cancellationToken);
        await using (var oldSetup = new NpgsqlCommand(
            """
            UPDATE email.email_deliveries
            SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                images_cipher = NULL
            WHERE user_id = $1 AND purpose = 'enrollment' AND state = 'Pending'
            """, connection, tx))
        {
            oldSetup.Parameters.AddWithValue(userId);
            await oldSetup.ExecuteNonQueryAsync(cancellationToken);
        }
        if (audit is not null) await audit(connection, tx);
        return new AdminEnrollmentStart(revision, expiresAt, setupToken);
    }

    /// <summary>T23 (ADR-0061) Admin-assisted enrollment, step 2 (public setup link): the
    /// approver supplies a locally generated TOTP seed and current code. The seed is stored
    /// sealed as pending only; a short confirmation code is returned once for the phone
    /// confirmation and the enrollment stays ineligible until an Admin activates it.</summary>
    public async Task<SetupConfirmation> ConfirmAdminEnrollmentSetupAsync(string setupToken,
        string? approverSecret, string? code, Guid? expectedApplicationId,
        CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, Guid?, Task>? audit = null)
    {
        if (string.IsNullOrWhiteSpace(setupToken) || setupToken.Length > 128)
            return new SetupConfirmation(TotpConfirmStatus.NotPending);
        var setupHash = Hash(setupToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        Guid userId;
        Guid? adminId;
        Guid applicationId;
        string storedHash;
        int revision;
        DateTimeOffset? expiresAt;
        await using (var read = new NpgsqlCommand(
            """
            SELECT user_id, setup_hash, setup_expires_at, setup_admin_id,
                   setup_application_id, enrollment_revision, secret_cipher, confirmed_at,
                   pending_secret_cipher
            FROM email.approver_totp_credentials
            WHERE setup_hash = $1
            FOR UPDATE
            """, connection, tx))
        {
            read.Parameters.AddWithValue(setupHash);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new SetupConfirmation(TotpConfirmStatus.NotPending);
            userId = reader.GetGuid(0);
            storedHash = reader.GetString(1);
            expiresAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
            adminId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
            applicationId = reader.IsDBNull(4) ? Guid.Empty : reader.GetGuid(4);
            revision = reader.GetInt32(5);
            if (!reader.IsDBNull(6) || !reader.IsDBNull(7) || !reader.IsDBNull(8))
                return new SetupConfirmation(TotpConfirmStatus.NotPending);
        }
        if (!FixedHashEquals(setupToken, storedHash))
            return new SetupConfirmation(TotpConfirmStatus.NotPending);
        if (expiresAt is null || expiresAt <= DateTimeOffset.UtcNow)
            return new SetupConfirmation(TotpConfirmStatus.NotPending);
        if (expectedApplicationId is { } expected && expected != applicationId)
            return new SetupConfirmation(TotpConfirmStatus.NotPending);
        if (string.IsNullOrWhiteSpace(approverSecret) || approverSecret.Length > 128
            || string.IsNullOrWhiteSpace(code))
            return new SetupConfirmation(TotpConfirmStatus.InvalidCode, UserId: userId,
                AdminId: adminId, ApplicationId: applicationId, Revision: revision);
        byte[] secret;
        try
        {
            secret = Totp.Base32Decode(approverSecret);
        }
        catch (FormatException)
        {
            return new SetupConfirmation(TotpConfirmStatus.InvalidCode, UserId: userId,
                AdminId: adminId, ApplicationId: applicationId, Revision: revision);
        }
        if (secret.Length is < 16 or > 64)
            return new SetupConfirmation(TotpConfirmStatus.InvalidCode, UserId: userId,
                AdminId: adminId, ApplicationId: applicationId, Revision: revision);
        var step = Totp.Verify(secret, code, DateTimeOffset.UtcNow);
        if (step is null)
            return new SetupConfirmation(TotpConfirmStatus.InvalidCode, UserId: userId,
                AdminId: adminId, ApplicationId: applicationId, Revision: revision);

        var key = await KeyAsync(cancellationToken);
        var confirmationCode = NewConfirmationCode();
        await using (var confirmed = new NpgsqlCommand(
            """
            UPDATE email.approver_totp_credentials
            SET pending_secret_cipher = $2, last_timestep = $3,
                failed_count = 0, locked_until = NULL, updated_at = now(),
                setup_hash = NULL, setup_expires_at = NULL,
                activation_code_hash = $4,
                activation_expires_at = clock_timestamp() + interval '24 hours'
            WHERE user_id = $1 AND confirmed_at IS NULL AND secret_cipher IS NULL
              AND pending_secret_cipher IS NULL AND setup_hash = $5
            """, connection, tx))
        {
            confirmed.Parameters.AddWithValue(userId);
            confirmed.Parameters.AddWithValue(Sealed.Seal(key, approverSecret.Trim().ToUpperInvariant()));
            confirmed.Parameters.AddWithValue(step.Value);
            confirmed.Parameters.AddWithValue(Hash(confirmationCode));
            confirmed.Parameters.AddWithValue(setupHash);
            if (await confirmed.ExecuteNonQueryAsync(cancellationToken) != 1)
                return new SetupConfirmation(TotpConfirmStatus.NotPending, UserId: userId,
                    AdminId: adminId, ApplicationId: applicationId, Revision: revision);
        }
        if (audit is not null) await audit(connection, tx, userId, adminId);
        await tx.CommitAsync(cancellationToken);
        return new SetupConfirmation(TotpConfirmStatus.Confirmed, confirmationCode, userId, adminId,
            applicationId, revision);
    }

    /// <summary>T23 (ADR-0061) Admin-assisted enrollment, step 3: after phone confirmation the
    /// Admin enters the approver's short confirmation code. Only this activation moves the
    /// pending sealed seed into the confirmed credential; wrong/expired codes change nothing.</summary>
    public async Task<TotpConfirmStatus> ActivateAdminEnrollmentAsync(Guid userId, string? code,
        Guid applicationId, Guid adminId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, Guid?, Task>? audit = null)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length > 64)
            return TotpConfirmStatus.InvalidCode;
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        string? pendingSecret;
        string? activationHash;
        DateTimeOffset? activationExpires;
        Guid? setupApplicationId;
        await using (var read = new NpgsqlCommand(
            """
            SELECT pending_secret_cipher, activation_code_hash, activation_expires_at,
                   confirmed_at, secret_cipher, setup_application_id
            FROM email.approver_totp_credentials WHERE user_id = $1 FOR UPDATE
            """, connection, tx))
        {
            read.Parameters.AddWithValue(userId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return TotpConfirmStatus.NotPending;
            pendingSecret = reader.IsDBNull(0) ? null : reader.GetString(0);
            activationHash = reader.IsDBNull(1) ? null : reader.GetString(1);
            activationExpires = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
            DateTimeOffset? confirmedAt = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3);
            var secret = reader.IsDBNull(4) ? null : reader.GetString(4);
            setupApplicationId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
            if (confirmedAt is not null || secret is not null || pendingSecret is null
                || activationHash is null || activationExpires is null
                || activationExpires <= DateTimeOffset.UtcNow)
                return TotpConfirmStatus.NotPending;
        }
        if (setupApplicationId != applicationId) return TotpConfirmStatus.NotPending;
        if (!FixedHashEquals(code.Trim().ToUpperInvariant(), activationHash))
            return TotpConfirmStatus.InvalidCode;
        await using (var activated = new NpgsqlCommand(
            """
            UPDATE email.approver_totp_credentials
            SET secret_cipher = pending_secret_cipher, pending_secret_cipher = NULL,
                confirmed_at = now(), activation_code_hash = NULL, activation_expires_at = NULL,
                setup_application_id = NULL, setup_admin_id = NULL,
                failed_count = 0, locked_until = NULL, updated_at = now()
            WHERE user_id = $1 AND confirmed_at IS NULL AND secret_cipher IS NULL
              AND pending_secret_cipher IS NOT NULL AND activation_code_hash IS NOT NULL
            """, connection, tx))
        {
            activated.Parameters.AddWithValue(userId);
            if (await activated.ExecuteNonQueryAsync(cancellationToken) != 1)
                return TotpConfirmStatus.NotPending;
        }
        if (audit is not null) await audit(connection, tx, userId, adminId);
        await tx.CommitAsync(cancellationToken);
        return TotpConfirmStatus.Confirmed;
    }

    public async Task<bool> IsSetupPendingAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM email.approver_totp_credentials
                           WHERE user_id = $1 AND confirmed_at IS NULL AND secret_cipher IS NULL
                             AND pending_secret_cipher IS NOT NULL AND activation_code_hash IS NOT NULL)
            """, connection);
        command.Parameters.AddWithValue(userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<TotpConfirmStatus> ConfirmEnrollmentAsync(Guid userId, string? code,
        CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        string? sealedSecret;
        DateTimeOffset? confirmedAt;
        await using (var read = new NpgsqlCommand(
            """
            SELECT secret_cipher, confirmed_at FROM email.approver_totp_credentials
            WHERE user_id = $1 FOR UPDATE
            """, connection, tx))
        {
            read.Parameters.AddWithValue(userId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return TotpConfirmStatus.NotPending;
            sealedSecret = reader.IsDBNull(0) ? null : reader.GetString(0);
            confirmedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
        }
        if (sealedSecret is null || confirmedAt is not null) return TotpConfirmStatus.NotPending;
        var key = await KeyAsync(cancellationToken);
        byte[] secret;
        try
        {
            secret = Totp.Base32Decode(Sealed.Open(key, sealedSecret));
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException
            or InvalidOperationException)
        {
            return TotpConfirmStatus.InvalidCode;
        }
        var now = DateTimeOffset.UtcNow;
        var step = Totp.Verify(secret, code, now);
        if (step is null)
        {
            await using var failed = new NpgsqlCommand(
                "UPDATE email.approver_totp_credentials SET failed_count = failed_count + 1, updated_at = now() WHERE user_id = $1",
                connection, tx);
            failed.Parameters.AddWithValue(userId);
            await failed.ExecuteNonQueryAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return TotpConfirmStatus.InvalidCode;
        }
        await using (var confirmed = new NpgsqlCommand(
            """
            UPDATE email.approver_totp_credentials
            SET confirmed_at = now(), last_timestep = $2, failed_count = 0, locked_until = NULL,
                updated_at = now()
            WHERE user_id = $1
            """, connection, tx))
        {
            confirmed.Parameters.AddWithValue(userId);
            confirmed.Parameters.AddWithValue(step.Value);
            await confirmed.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeForApproverAsync(userId, "seed_rotated", connection, cancellationToken);
        if (audit is not null) await audit(connection, tx);
        await tx.CommitAsync(cancellationToken);
        return TotpConfirmStatus.Confirmed;
    }

    public async Task ResetAsync(Guid userId, CancellationToken cancellationToken = default,
        Func<NpgsqlConnection, NpgsqlTransaction, Task>? audit = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        await using (var reset = new NpgsqlCommand(
            """
            INSERT INTO email.approver_totp_credentials
                (user_id, secret_cipher, enrollment_revision, confirmed_at, last_timestep,
                 failed_count, locked_until, updated_at)
            VALUES ($1, NULL, 1, NULL, NULL, 0, NULL, now())
            ON CONFLICT (user_id) DO UPDATE
            SET secret_cipher = NULL, confirmed_at = NULL,
                enrollment_revision = email.approver_totp_credentials.enrollment_revision + 1,
                last_timestep = NULL, failed_count = 0, locked_until = NULL, updated_at = now(),
                setup_hash = NULL, setup_expires_at = NULL, setup_admin_id = NULL,
                setup_application_id = NULL, pending_secret_cipher = NULL,
                activation_code_hash = NULL, activation_expires_at = NULL,
                handoff_hash = NULL, handoff_expires_at = NULL, handoff_admin_id = NULL,
                handoff_application_id = NULL
            """, connection, tx))
        {
            reset.Parameters.AddWithValue(userId);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }
        await RevokeForApproverAsync(userId, "totp_reset", connection, cancellationToken);
        if (audit is not null) await audit(connection, tx);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<bool> IsEnrollmentCurrentAsync(Guid userId, int revision,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM email.approver_totp_credentials
                           WHERE user_id = $1 AND enrollment_revision = $2
                             AND confirmed_at IS NOT NULL AND secret_cipher IS NOT NULL)
            """, connection);
        command.Parameters.AddWithValue(userId);
        command.Parameters.AddWithValue(revision);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Verifies one TOTP code against the approver's confirmed enrollment and, in the
    /// same transaction, spends the accepted timestep and issues a scoped ticket. The
    /// credential row is locked FOR UPDATE so concurrent verifications for the same timestep
    /// across tasks issue at most one ticket. Failures increment the approver-wide budget and
    /// lock out after <see cref="MaxFailedAttempts"/>.</summary>
    public async Task<TotpVerifyResult> VerifyAndIssueTicketAsync(EmailApprovalToken token, string rawToken,
        string? code, TimeSpan ticketLifetime, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (!FixedHashEquals(rawToken, token.TokenHash)) return new TotpVerifyResult(TotpVerifyStatus.InvalidToken);

        string? sealedSecret;
        DateTimeOffset? confirmedAt;
        int revision;
        long? lastTimestep;
        int failedCount;
        DateTimeOffset? lockedUntil;
        await using (var read = new NpgsqlCommand(
            """
            SELECT secret_cipher, confirmed_at, enrollment_revision, last_timestep, failed_count, locked_until
            FROM email.approver_totp_credentials WHERE user_id = $1 FOR UPDATE
            """, connection, tx))
        {
            read.Parameters.AddWithValue(token.ApproverId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new TotpVerifyResult(TotpVerifyStatus.NotEnrolled);
            sealedSecret = reader.IsDBNull(0) ? null : reader.GetString(0);
            confirmedAt = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
            revision = reader.GetInt32(2);
            lastTimestep = reader.IsDBNull(3) ? null : reader.GetInt64(3);
            failedCount = reader.GetInt32(4);
            lockedUntil = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5);
        }
        if (sealedSecret is null || confirmedAt is null)
            return new TotpVerifyResult(TotpVerifyStatus.NotEnrolled);
        if (lockedUntil is { } locked && locked > now)
            return new TotpVerifyResult(TotpVerifyStatus.Locked, FailedCount: failedCount);

        var key = await KeyAsync(cancellationToken);
        byte[] secret;
        try
        {
            secret = Totp.Base32Decode(Sealed.Open(key, sealedSecret));
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException
            or InvalidOperationException)
        {
            return new TotpVerifyResult(TotpVerifyStatus.Failed, FailedCount: failedCount);
        }
        var step = Totp.Verify(secret, code, now);
        var replay = step is not null && lastTimestep is { } last && step.Value <= last;

        if (step is null || replay)
        {
            failedCount++;
            var lockNow = failedCount >= MaxFailedAttempts;
            var nextLockedUntil = lockNow ? now + LockoutDuration : (DateTimeOffset?)null;
            await using (var failed = new NpgsqlCommand(
                """
                UPDATE email.approver_totp_credentials
                SET failed_count = $2, locked_until = $3, updated_at = now()
                WHERE user_id = $1
                """, connection, tx))
            {
                failed.Parameters.AddWithValue(token.ApproverId);
                failed.Parameters.AddWithValue(lockNow ? 0 : failedCount);
                failed.Parameters.AddWithValue(lockNow ? nextLockedUntil! : DBNull.Value);
                await failed.ExecuteNonQueryAsync(cancellationToken);
            }
            if (lockNow)
            {
                await using var tickets = new NpgsqlCommand(
                    """
                    UPDATE email.approval_tickets
                    SET invalidated_at = now(), invalidation_reason = 'lockout'
                    WHERE approver_id = $1 AND invalidated_at IS NULL
                    """, connection, tx);
                tickets.Parameters.AddWithValue(token.ApproverId);
                await tickets.ExecuteNonQueryAsync(cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
            return new TotpVerifyResult(lockNow ? TotpVerifyStatus.Locked : TotpVerifyStatus.Failed,
                FailedCount: failedCount, Replayed: replay);
        }

        // Spend the timestep atomically; the row lock already serialized this enrollment.
        await using (var spend = new NpgsqlCommand(
            """
            UPDATE email.approver_totp_credentials
            SET last_timestep = $2, failed_count = 0, locked_until = NULL, updated_at = now()
            WHERE user_id = $1 AND (last_timestep IS NULL OR last_timestep < $2)
            """, connection, tx))
        {
            spend.Parameters.AddWithValue(token.ApproverId);
            spend.Parameters.AddWithValue(step.Value);
            if (await spend.ExecuteNonQueryAsync(cancellationToken) == 0)
                return new TotpVerifyResult(TotpVerifyStatus.Failed, Replayed: true);
        }
        await using (var rotate = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = now(), invalidation_reason = 'rotated'
            WHERE token_id = $1 AND invalidated_at IS NULL
            """, connection, tx))
        {
            rotate.Parameters.AddWithValue(token.Id);
            await rotate.ExecuteNonQueryAsync(cancellationToken);
        }
        var ticketId = Guid.NewGuid();
        var ticketSecret = NewTicketSecret();
        var csrf = NewCsrfToken();
        var expiresAt = now + ticketLifetime;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO email.approval_tickets
                (id, application_id, human_task_id, token_id, token_hash, approver_id,
                 enrollment_revision, ticket_hash, csrf_token, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            """, connection, tx))
        {
            insert.Parameters.AddWithValue(ticketId);
            insert.Parameters.AddWithValue(token.ApplicationId);
            insert.Parameters.AddWithValue(token.HumanTaskId);
            insert.Parameters.AddWithValue(token.Id);
            insert.Parameters.AddWithValue(token.TokenHash);
            insert.Parameters.AddWithValue(token.ApproverId);
            insert.Parameters.AddWithValue(revision);
            insert.Parameters.AddWithValue(Hash(ticketSecret));
            insert.Parameters.AddWithValue(csrf);
            insert.Parameters.AddWithValue(expiresAt);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        return new TotpVerifyResult(TotpVerifyStatus.Ok, ticketId, ticketSecret, csrf, expiresAt);
    }

    /// <summary>Resolves a ticket cookie with a constant-time hash comparison.</summary>
    public async Task<EmailApprovalTicketContext?> ResolveTicketAsync(string rawTicket,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawTicket) || rawTicket.Length > 128) return null;
        var hash = Hash(rawTicket);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT t.id, t.application_id, t.human_task_id, t.token_id, t.token_hash,
                   t.approver_id, t.enrollment_revision, t.csrf_token, t.expires_at,
                   t.invalidated_at, t.invalidation_reason, t.decided_at, t.ticket_hash,
                   tok.approver_id, tok.assignment_revision, tok.record_id, tok.field,
                   tok.attachment_id, tok.source_sha256, tok.mayan_document_id, tok.mayan_file_id,
                   tok.mayan_version_id, tok.expires_at, tok.consumed_at, tok.consumed_outcome,
                   tok.consumed_ticket_id, tok.invalidated_at, tok.invalidation_reason
            FROM email.approval_tickets t
            JOIN email.approval_tokens tok ON tok.id = t.token_id
            WHERE t.ticket_hash = $1
            """, connection);
        command.Parameters.AddWithValue(hash);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var storedTicketHash = reader.GetString(12);
        if (!FixedHashEquals(rawTicket, storedTicketHash)) return null;
        var token = new EmailApprovalToken(reader.GetGuid(3), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(13), reader.GetInt32(14), reader.GetString(4), reader.GetGuid(15),
            reader.GetString(16), reader.GetGuid(17), reader.GetString(18), reader.GetInt64(19),
            reader.GetInt64(20), reader.GetInt64(21), reader.GetFieldValue<DateTimeOffset>(22),
            reader.IsDBNull(23) ? null : reader.GetFieldValue<DateTimeOffset>(23),
            reader.IsDBNull(24) ? null : reader.GetString(24),
            reader.IsDBNull(25) ? null : reader.GetGuid(25),
            reader.IsDBNull(26) ? null : reader.GetFieldValue<DateTimeOffset>(26),
            reader.IsDBNull(27) ? null : reader.GetString(27));
        return new EmailApprovalTicketContext(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5), reader.GetInt32(6),
            reader.GetString(7), reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11), token);
    }

    public async Task InvalidateTicketAsync(Guid ticketId, string reason,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE email.approval_tickets
            SET invalidated_at = now(), invalidation_reason = $2
            WHERE id = $1 AND invalidated_at IS NULL
            """, connection);
        command.Parameters.AddWithValue(ticketId);
        command.Parameters.AddWithValue(reason);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class EmailApprovalRegistration
{
    /// <summary>ADR-0061: the services that issue an Email Approval link. Every host that can open a
    /// Human Task needs them: the worker opens the tasks of a running Workflow, and without them
    /// the approver is never emailed.</summary>
    public static IServiceCollection AddEmailApprovals(this IServiceCollection services)
    {
        services.AddSingleton(sp => new ApprovalEmailSender(
            () => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
                ?? throw new InvalidOperationException("Audit:ConnectionString is required (approval emails, T11)."),
            sp.GetRequiredService<IOutbox>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IConfiguration>()["EmailDesigner:DeliveryKeySecret"] ?? "EmailDesigner:DeliveryKey"));
        // T9: hash-only approval tokens, sealed TOTP credentials and verification tickets.
        services.AddSingleton(sp => new EmailApprovals(
            () => sp.GetRequiredService<IConfiguration>()["Workflows:ConnectionString"]
                ?? throw new InvalidOperationException("Workflows:ConnectionString is required (Email Approval, T9)."),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<IConfiguration>()["EmailApproval:TotpKeySecret"] ?? "EmailApproval:TotpKey"));
        return services;
    }
}
