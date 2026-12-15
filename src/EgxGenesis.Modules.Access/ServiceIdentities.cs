using System.Security.Claims;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

/// <summary>One Service Identity (ADR-0032, #89): a Keycloak client an internal system
/// authenticates as. Internal identities are reserved for the platform's own routes and can
/// never hold grants.</summary>
public sealed record ServiceIdentity(Guid Id, string Key, string Name, string ClientId,
    Guid? PartnerId, bool Internal, DateTimeOffset CreatedAt = default);

/// <summary>A Service Identity's key or client id already exists (#89).</summary>
public sealed class ServiceIdentityExistsException(string key)
    : Exception($"A Service Identity with key or client id '{key}' already exists.");

/// <summary>The internal identity cannot be granted Endpoints (#89).</summary>
public sealed class InternalIdentityNotGrantableException()
    : Exception("The internal identity cannot hold grants.");

public interface IServiceIdentities
{
    Task<ServiceIdentity?> FindByClientIdAsync(string clientId, CancellationToken cancellationToken = default);
    Task<ServiceIdentity?> FindByKeyAsync(string key, CancellationToken cancellationToken = default);
    Task<ServiceIdentity?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ServiceIdentity>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates a non-internal Service Identity. When <paramref name="actorId"/> is
    /// supplied, the creation audit row commits in the same transaction.</summary>
    Task<ServiceIdentity> CreateAsync(string key, string name, string clientId, Guid? partnerId,
        CancellationToken cancellationToken = default, Guid? actorId = null);

    Task GrantAsync(Guid serviceId, Guid applicationId, string endpointKey, bool crossPartner,
        Guid actorId, CancellationToken cancellationToken = default);
    Task RevokeAsync(Guid serviceId, Guid applicationId, string endpointKey,
        Guid actorId, CancellationToken cancellationToken = default);
    Task<bool> IsGrantedAsync(Guid serviceId, Guid applicationId, string endpointKey,
        CancellationToken cancellationToken = default);
    Task<bool> IsCrossPartnerAsync(Guid serviceId, Guid applicationId, string endpointKey,
        CancellationToken cancellationToken = default); // the audit payload's crossPartner and the Partner-mode choice need the flag, not just a bool
}

/// <summary>Claims the Service Identity bearer scheme adds after validating a Keycloak
/// service-account token (#89).</summary>
public static class ServiceIdentityAuthentication
{
    public const string Scheme = "ServiceIdentity";
    public const string Policy = "ServiceIdentity";
    public const string IdClaim = "egx:service_id";
    public const string InternalClaim = "egx:service_internal";
    public const string PartnerClaim = "egx:service_partner_id";

    /// <summary>The Service Identity a validated principal carries, or null for a person.</summary>
    public static ServiceIdentity? IdentityOf(ClaimsPrincipal principal)
    {
        if (!Guid.TryParse(principal.FindFirst(IdClaim)?.Value, out var id))
            return null;
        var internalClaim = principal.FindFirst(InternalClaim)?.Value;
        var partner = Guid.TryParse(principal.FindFirst(PartnerClaim)?.Value, out var partnerId)
            ? partnerId : (Guid?)null;
        return new ServiceIdentity(id, "", "", "", partner, internalClaim == "true");
    }

    public static bool IsInternal(ClaimsPrincipal principal) =>
        principal.FindFirst(InternalClaim)?.Value == "true";
}

internal sealed class ServiceIdentities(Func<string> connectionString) : IServiceIdentities
{
    private string? resolved;
    private string ConnectionString() => resolved ??= connectionString();

    private const string Columns =
        "id, key, name, client_id, partner_id, internal, created_at";

    public Task<ServiceIdentity?> FindByClientIdAsync(string clientId,
        CancellationToken cancellationToken = default) =>
        FindOneAsync("client_id = $1", clientId, cancellationToken);

    public Task<ServiceIdentity?> FindByKeyAsync(string key,
        CancellationToken cancellationToken = default) =>
        FindOneAsync("key = $1", key, cancellationToken);

    public Task<ServiceIdentity?> FindByIdAsync(Guid id,
        CancellationToken cancellationToken = default) =>
        FindOneAsync("id = $1", id, cancellationToken);

    private Task<ServiceIdentity?> FindOneAsync(string predicate, object value,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsync(ConnectionString(), null, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                $"SELECT {Columns} FROM access.service_identities WHERE {predicate}", conn);
            cmd.Parameters.AddWithValue(value);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
        });

    public Task<IReadOnlyList<ServiceIdentity>> ListAsync(CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync<IReadOnlyList<ServiceIdentity>>(ConnectionString(), null, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    $"SELECT {Columns} FROM access.service_identities ORDER BY key", conn);
                var items = new List<ServiceIdentity>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
                return items;
            });

    public async Task<ServiceIdentity> CreateAsync(string key, string name, string clientId,
        Guid? partnerId, CancellationToken cancellationToken = default, Guid? actorId = null)
    {
        try
        {
            await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access",
                null, actorId, PartnerScope.Internal, cancellationToken);
            ServiceIdentity created;
            await using (var cmd = new NpgsqlCommand(
                """
                INSERT INTO access.service_identities (key, name, client_id, partner_id, internal)
                VALUES ($1, $2, $3, $4, false)
                RETURNING id, key, name, client_id, partner_id, internal, created_at
                """, scope.Connection, scope.Transaction))
            {
                cmd.Parameters.AddWithValue(key);
                cmd.Parameters.AddWithValue(name);
                cmd.Parameters.AddWithValue(clientId);
                cmd.Parameters.AddWithValue(partnerId is { } id ? id : DBNull.Value);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                created = Read(reader);
            }
            if (actorId is { } actor)
                await AppendAuditAsync(scope, "service_identity.created", actor, new Dictionary<string, string?>
                {
                    ["service"] = created.Id.ToString(),
                    ["key"] = key,
                    ["clientId"] = clientId,
                }, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
            return created;
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            throw new ServiceIdentityExistsException(key);
        }
    }

    public async Task GrantAsync(Guid serviceId, Guid applicationId, string endpointKey,
        bool crossPartner, Guid actorId, CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access",
            applicationId, actorId, PartnerScope.Internal, cancellationToken);
        if (await IsInternalAsync(scope, serviceId, cancellationToken))
            throw new InternalIdentityNotGrantableException();
        await using (var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.service_grants (service_id, application_id, endpoint_key, cross_partner)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (service_id, application_id, endpoint_key)
            DO UPDATE SET cross_partner = EXCLUDED.cross_partner
            """, scope.Connection, scope.Transaction))
        {
            cmd.Parameters.AddWithValue(serviceId);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(endpointKey);
            cmd.Parameters.AddWithValue(crossPartner);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        await AppendAuditAsync(scope, "service.granted", actorId, new Dictionary<string, string?>
        {
            ["application"] = applicationId.ToString(),
            ["service"] = serviceId.ToString(),
            ["endpointKey"] = endpointKey,
            ["crossPartner"] = crossPartner.ToString(),
        }, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    public async Task RevokeAsync(Guid serviceId, Guid applicationId, string endpointKey,
        Guid actorId, CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_access",
            applicationId, actorId, PartnerScope.Internal, cancellationToken);
        if (await IsInternalAsync(scope, serviceId, cancellationToken))
            throw new InternalIdentityNotGrantableException();
        await using (var cmd = new NpgsqlCommand(
            """
            DELETE FROM access.service_grants
            WHERE service_id = $1 AND application_id = $2 AND endpoint_key = $3
            """, scope.Connection, scope.Transaction))
        {
            cmd.Parameters.AddWithValue(serviceId);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(endpointKey);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        await AppendAuditAsync(scope, "service.revoked", actorId, new Dictionary<string, string?>
        {
            ["application"] = applicationId.ToString(),
            ["service"] = serviceId.ToString(),
            ["endpointKey"] = endpointKey,
        }, cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    public Task<bool> IsGrantedAsync(Guid serviceId, Guid applicationId, string endpointKey,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM access.service_grants
                    WHERE service_id = $1 AND application_id = $2 AND endpoint_key = $3)
                """, conn);
            cmd.Parameters.AddWithValue(serviceId);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(endpointKey);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });

    public Task<bool> IsCrossPartnerAsync(Guid serviceId, Guid applicationId, string endpointKey,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT coalesce((
                    SELECT cross_partner FROM access.service_grants
                    WHERE service_id = $1 AND application_id = $2 AND endpoint_key = $3), false)
                """, conn);
            cmd.Parameters.AddWithValue(serviceId);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(endpointKey);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });

    private static async Task<bool> IsInternalAsync(ApplicationTransaction scope, Guid serviceId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT internal FROM access.service_identities WHERE id = $1",
            scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(serviceId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task AppendAuditAsync(ApplicationTransaction scope, string eventType,
        Guid actor, IReadOnlyDictionary<string, string?> details, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_access");
        await using var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'",
            scope.Connection, scope.Transaction);
        await timeout.ExecuteNonQueryAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT audit.append($1, $2, $3::jsonb)", scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(eventType);
        cmd.Parameters.AddWithValue(actor.ToString());
        cmd.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(details));
        await cmd.ExecuteScalarAsync(cancellationToken);
    }

    private static ServiceIdentity Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetBoolean(5),
        reader.GetFieldValue<DateTimeOffset>(6));
}

public static class ServiceIdentitiesRegistration
{
    public static IServiceCollection AddServiceIdentities(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString) =>
        services.AddSingleton<IServiceIdentities>(sp => new ServiceIdentities(
            () => connectionString(sp)));
}
