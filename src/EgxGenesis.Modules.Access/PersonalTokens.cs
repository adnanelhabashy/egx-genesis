using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Access;

public interface IPersonalTokens
{
    Task<CreatedPersonalToken> CreateAsync(Guid applicationId, Guid userId, string name,
        string[] scopes, TimeSpan lifetime, string applicationRolesHash,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PersonalTokenSummary>> ListAsync(Guid applicationId, Guid userId,
        bool canAdminister, CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(Guid applicationId, Guid userId, bool canAdminister, Guid tokenId,
        CancellationToken cancellationToken = default);

    Task<PersonalTokenPrincipal?> AuthenticateAsync(string token,
        CancellationToken cancellationToken = default);
}

public sealed record CreatedPersonalToken(Guid Id, string Token, string[] Scopes, DateTimeOffset ExpiresAt);

public sealed record PersonalTokenSummary(Guid Id, string Name, string[] Scopes,
    DateTimeOffset? LastUsedAt, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

public sealed record PersonalTokenPrincipal(Guid ApplicationId, Guid UserId, Guid TokenId,
    string[] Scopes, string ApplicationRolesHash);

/// <summary>The owner already holds the maximum of 10 live Personal API Tokens (#244).</summary>
public sealed class PersonalTokenLimitException : Exception;

/// <summary>
/// Personal API Tokens (ADR-0031, issue #244). The plaintext is 32 random bytes, base64url
/// encoded, returned only by <see cref="CreateAsync"/>; PostgreSQL stores only its SHA-256.
/// Every write appends its audit row in the same transaction (ADR-0053), never the secret.
/// </summary>
internal sealed class PersonalTokens(Func<string> connectionString, IAudit audit, TimeProvider time)
    : IPersonalTokens
{
    public const int MaxLiveTokens = 10;
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(90);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365);

    public async Task<CreatedPersonalToken> CreateAsync(Guid applicationId, Guid userId, string name,
        string[] scopes, TimeSpan lifetime, string applicationRolesHash,
        CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime));

        var plaintext = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = Hash(plaintext);
        var id = Guid.NewGuid();
        var expiresAt = time.GetUtcNow().Add(lifetime);

        await using var tx = await ApplicationScope.BeginAsync(
            ConnectionString(), "egx_access", applicationId, userId, PartnerScope.Internal, cancellationToken);
        // Two concurrent creations must not both pass the 10-live-token ceiling.
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(244, hashtext($1))", tx.Connection, tx.Transaction))
        {
            lockCmd.Parameters.AddWithValue($"{applicationId}:{userId}");
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var count = new NpgsqlCommand(
            "SELECT count(*) FROM access.personal_tokens WHERE revoked_at IS NULL AND expires_at > now()",
            tx.Connection, tx.Transaction))
        {
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= MaxLiveTokens)
                throw new PersonalTokenLimitException();
        }

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO access.personal_tokens
                (id, application_id, user_id, name, token_hash, scopes, application_roles_hash, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            """, tx.Connection, tx.Transaction))
        {
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(userId);
            insert.Parameters.AddWithValue(name);
            insert.Parameters.AddWithValue(hash);
            insert.Parameters.AddWithValue(scopes);
            insert.Parameters.AddWithValue(applicationRolesHash);
            insert.Parameters.AddWithValue(expiresAt.UtcDateTime);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await audit.RecordAsync(tx.Connection, tx.Transaction, new AuditEvent(
            "token.created", userId.ToString(), new Dictionary<string, string?>
            {
                ["application"] = applicationId.ToString(),
                ["name"] = name,
                ["scopes"] = string.Join(",", scopes),
                ["tokenId"] = id.ToString(),
            }), cancellationToken);

        await tx.Transaction.CommitAsync(cancellationToken);
        return new CreatedPersonalToken(id, plaintext, scopes, expiresAt);
    }

    public async Task<IReadOnlyList<PersonalTokenSummary>> ListAsync(Guid applicationId, Guid userId,
        bool canAdminister, CancellationToken cancellationToken = default)
    {
        await using var tx = await ApplicationScope.BeginAsync(
            ConnectionString(), "egx_access", applicationId, userId, PartnerScope.Internal, cancellationToken);
        await SetAdminAsync(tx, canAdminister, cancellationToken);

        var items = new List<PersonalTokenSummary>();
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT id, name, scopes, last_used_at, expires_at, created_at, revoked_at
            FROM access.personal_tokens
            ORDER BY created_at DESC, id
            """, tx.Connection, tx.Transaction))
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new PersonalTokenSummary(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetFieldValue<string[]>(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetFieldValue<DateTimeOffset>(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6)));
        }
        await tx.Transaction.CommitAsync(cancellationToken);
        return items;
    }

    public async Task<bool> RevokeAsync(Guid applicationId, Guid userId, bool canAdminister, Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        await using var tx = await ApplicationScope.BeginAsync(
            ConnectionString(), "egx_access", applicationId, userId, PartnerScope.Internal, cancellationToken);
        await SetAdminAsync(tx, canAdminister, cancellationToken);

        string name;
        string[] scopes;
        await using (var read = new NpgsqlCommand(
            "SELECT name, scopes, revoked_at FROM access.personal_tokens WHERE id = $1",
            tx.Connection, tx.Transaction))
        {
            read.Parameters.AddWithValue(tokenId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return false;
            name = reader.GetString(0);
            scopes = reader.GetFieldValue<string[]>(1);
            if (!reader.IsDBNull(2))
                return true; // already revoked: idempotent, audited once
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE access.personal_tokens SET revoked_at = now() WHERE id = $1",
            tx.Connection, tx.Transaction))
        {
            update.Parameters.AddWithValue(tokenId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await audit.RecordAsync(tx.Connection, tx.Transaction, new AuditEvent(
            "token.revoked", userId.ToString(), new Dictionary<string, string?>
            {
                ["application"] = applicationId.ToString(),
                ["name"] = name,
                ["scopes"] = string.Join(",", scopes),
                ["tokenId"] = tokenId.ToString(),
            }), cancellationToken);

        await tx.Transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<PersonalTokenPrincipal?> AuthenticateAsync(string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        var hash = Hash(token);

        // No Application or user is known yet: app.token_hash admits only the presented token.
        await using var tx = await ApplicationScope.BeginAsync(
            ConnectionString(), "egx_access", null, null, PartnerScope.Internal, cancellationToken);
        await using (var setHash = new NpgsqlCommand(
            "SELECT set_config('app.token_hash', $1, true)", tx.Connection, tx.Transaction))
        {
            setHash.Parameters.AddWithValue(Convert.ToHexString(hash).ToLowerInvariant());
            await setHash.ExecuteNonQueryAsync(cancellationToken);
        }

        PersonalTokenPrincipal? principal = null;
        await using (var read = new NpgsqlCommand(
            """
            SELECT id, application_id, user_id, scopes, application_roles_hash
            FROM access.personal_tokens
            WHERE token_hash = $1 AND revoked_at IS NULL AND expires_at > now()
            """, tx.Connection, tx.Transaction))
        {
            read.Parameters.AddWithValue(hash);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                principal = new PersonalTokenPrincipal(
                    reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(0),
                    reader.GetFieldValue<string[]>(3), reader.GetString(4));
        }
        if (principal is null)
            return null;

        await using (var touch = new NpgsqlCommand(
            "UPDATE access.personal_tokens SET last_used_at = now() WHERE id = $1",
            tx.Connection, tx.Transaction))
        {
            touch.Parameters.AddWithValue(principal.TokenId);
            await touch.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.Transaction.CommitAsync(cancellationToken);
        return principal;
    }

    internal static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static async Task SetAdminAsync(ApplicationTransaction tx, bool canAdminister,
        CancellationToken cancellationToken)
    {
        if (!canAdminister)
            return;
        await using var cmd = new NpgsqlCommand(
            "SELECT set_config('app.token_admin', 'on', true)", tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private string ConnectionString() => connectionString();
}
