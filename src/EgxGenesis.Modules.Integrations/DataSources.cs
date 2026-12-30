using System.Text.Json;
using EgxGenesis.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Integrations;

/// <summary>A registered Data Source (#246): where an integration connects, whether it may
/// write, and the reference — never the value — of its credential.</summary>
public sealed record DataSource(
    Guid Id, Guid ApplicationId, string Key, string Name, string Kind, string Mode,
    bool IsProduction, string SecretReference, IReadOnlyList<string> AllowedHosts, string Settings);

public sealed record CreateDataSourceRequest(
    string Key, string Name, string Kind, string Mode, bool IsProduction,
    string? SecretReference, string[] AllowedHosts, string? Secret, string? Settings);
public sealed record UpdateDataSourceRequest(
    string? Name, string? Mode, bool? IsProduction, string? SecretReference,
    string[]? AllowedHosts, string? Secret, string? Settings = null);

public interface IDataSources
{
    Task<DataSource> CreateAsync(Guid applicationId, Guid actorId, CreateDataSourceRequest request, CancellationToken cancellationToken = default);
    Task<DataSource?> FindAsync(Guid applicationId, string key, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DataSource>> ListAsync(Guid applicationId, CancellationToken cancellationToken = default);
    Task<DataSource?> UpdateAsync(Guid applicationId, Guid actorId, string key, UpdateDataSourceRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A key already exists in this Application: the existing source keeps its secret.</summary>
public sealed class DataSourceKeyTakenException(string key)
    : Exception($"A Data Source with key '{key}' already exists.");

/// <summary>The kind is unknown or its settings are not valid (#485); nothing was written.</summary>
public sealed class InvalidDataSourceSettingsException(string kind)
    : Exception($"The settings are not valid for a Data Source of kind '{kind}'.");

/// <summary>The kind is neither built in nor a connector plugin enabled for the Application (#468);
/// nothing was written.</summary>
public sealed class ConnectorKindDisabledException(string kind)
    : Exception($"The connector kind '{kind}' is not enabled for this Application.");

// The row, its audit append and the secret write (#246): the row commits first, so a duplicate
// key answers 409 before ISecretStore.WriteAsync could overwrite another source's credential.
internal sealed class DataSourceModule(Func<string> connectionString, ISecretStore secretStore,
    IConnectorPlugins connectorPlugins) : IDataSources
{
    private const string Columns =
        "id, application_id, key, name, kind, mode, is_production, secret_reference, allowed_hosts, settings::text";

    public async Task<DataSource> CreateAsync(Guid applicationId, Guid actorId,
        CreateDataSourceRequest request, CancellationToken cancellationToken = default)
    {
        await CheckKindAsync(applicationId, actorId, request.Kind, request.Settings ?? "{}", cancellationToken);
        var reference = request.Secret is not null
            ? OpenBaoSecretStore.ReferenceFor(applicationId, request.Key)
            : request.SecretReference;
        if (string.IsNullOrWhiteSpace(reference))
            throw new ArgumentException("A Data Source needs a secret or a secret reference.", nameof(request));

        DataSource created;
        await using (var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_integrations",
            applicationId, actorId, PartnerScope.Internal, cancellationToken))
        {
            try
            {
                await using var cmd = new NpgsqlCommand(
                    $"""
                    INSERT INTO integrations.data_sources
                        (application_id, key, name, kind, mode, is_production, secret_reference,
                         allowed_hosts, settings, created_by)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb, $10)
                    RETURNING {Columns}
                    """, scope.Connection, scope.Transaction);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(request.Key);
                cmd.Parameters.AddWithValue(request.Name);
                cmd.Parameters.AddWithValue(request.Kind);
                cmd.Parameters.AddWithValue(request.Mode);
                cmd.Parameters.AddWithValue(request.IsProduction);
                cmd.Parameters.AddWithValue(reference);
                cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text,
                    request.AllowedHosts ?? []);
                cmd.Parameters.AddWithValue(request.Settings ?? "{}");
                cmd.Parameters.AddWithValue(actorId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                created = Read(reader);
            }
            catch (PostgresException exception) when (exception.SqlState == "23505")
            {
                throw new DataSourceKeyTakenException(request.Key);
            }

            await AppendAuditAsync(scope, "data_source.created", actorId, applicationId, request.Key,
                request.Mode, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
        }

        if (request.Secret is not null)
            await secretStore.WriteAsync(applicationId, request.Key, request.Secret, cancellationToken);
        return created;
    }

    private async Task CheckKindAsync(Guid applicationId, Guid actorId, string kind, string settings,
        CancellationToken cancellationToken)
    {
        if (!DataSourceKinds.IsBuiltIn(kind)
            && (await connectorPlugins.CheckAsync(applicationId, actorId, kind, cancellationToken)).State
                != ConnectorKindState.Enabled)
            throw new ConnectorKindDisabledException(kind);
        if (!DataSourceKinds.Accepts(kind, settings))
            throw new InvalidDataSourceSettingsException(kind);
    }

    public Task<DataSource?> FindAsync(Guid applicationId, string key,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(connectionString(), applicationId, null, PartnerScope.Internal,
            conn => FindAsync(conn, transaction: null, applicationId, key, cancellationToken));

    public Task<IReadOnlyList<DataSource>> ListAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync<IReadOnlyList<DataSource>>(connectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    $"SELECT {Columns} FROM integrations.data_sources WHERE application_id = $1 ORDER BY key",
                    conn);
                cmd.Parameters.AddWithValue(applicationId);
                var sources = new List<DataSource>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) sources.Add(Read(reader));
                return sources;
            });

    public async Task<DataSource?> UpdateAsync(Guid applicationId, Guid actorId, string key,
        UpdateDataSourceRequest request, CancellationToken cancellationToken = default)
    {
        DataSource updated;
        await using (var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_integrations",
            applicationId, actorId, PartnerScope.Internal, cancellationToken))
        {
            var existing = await FindAsync(scope.Connection, scope.Transaction, applicationId, key,
                cancellationToken);
            if (existing is null) return null;
            if (request.Settings is not null)
                await CheckKindAsync(applicationId, actorId, existing.Kind, request.Settings, cancellationToken);

            var reference = request.Secret is not null
                ? OpenBaoSecretStore.ReferenceFor(applicationId, key)
                : request.SecretReference ?? existing.SecretReference;
            await using var cmd = new NpgsqlCommand(
                $"""
                UPDATE integrations.data_sources
                SET name = $3, mode = $4, is_production = $5, secret_reference = $6, allowed_hosts = $7,
                    settings = $8::jsonb
                WHERE application_id = $1 AND key = $2
                RETURNING {Columns}
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(key);
            cmd.Parameters.AddWithValue(request.Name ?? existing.Name);
            cmd.Parameters.AddWithValue(request.Mode ?? existing.Mode);
            cmd.Parameters.AddWithValue(request.IsProduction ?? existing.IsProduction);
            cmd.Parameters.AddWithValue(reference);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text,
                request.AllowedHosts ?? existing.AllowedHosts.ToArray());
            cmd.Parameters.AddWithValue(request.Settings ?? existing.Settings);
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                updated = Read(reader);
            }

            await AppendAuditAsync(scope, "data_source.updated", actorId, applicationId, key,
                updated.Mode, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
        }

        if (request.Secret is not null)
            await secretStore.WriteAsync(applicationId, key, request.Secret, cancellationToken);
        return updated;
    }

    private static async Task<DataSource?> FindAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid applicationId, string key, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {Columns} FROM integrations.data_sources WHERE application_id = $1 AND key = $2",
            connection, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(key);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static DataSource Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.GetString(4), reader.GetString(5), reader.GetBoolean(6), reader.GetString(7),
        reader.GetFieldValue<string[]>(8), reader.GetString(9));

    // ADR-0053 / #220: audit.append inside the Data Source's own transaction, carrying only the
    // Application, key and mode — never the secret or its reference (#246).
    private static async Task AppendAuditAsync(ApplicationTransaction scope, string eventType, Guid actorId,
        Guid applicationId, string key, string mode, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_integrations");
        await using var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", scope.Connection,
            scope.Transaction);
        await timeout.ExecuteNonQueryAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT audit.append($1, $2, $3::jsonb)", scope.Connection,
            scope.Transaction);
        cmd.Parameters.AddWithValue(eventType);
        cmd.Parameters.AddWithValue(actorId.ToString());
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["application"] = applicationId.ToString(),
            ["key"] = key,
            ["mode"] = mode,
        }));
        await cmd.ExecuteScalarAsync(cancellationToken);
    }
}
