using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Applications;

public sealed record ApplicationInfo(Guid Id, string Slug, string Name);

// Applications module. Draft/Publish are refined on their own tickets; issue #59 adds the
// Application registry (ADR-0020): the slug catalog the host middleware resolves and the
// Admin creates Applications in.
public interface IApplications
{
    Task SaveDraft(Guid applicationId, string draft);
    Task Publish(Guid applicationId);
    Task Rollback(Guid applicationId);
    Task<Guid?> ResolveActiveRelease(Guid applicationId);

    Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default);

    /// <summary>Creates the Application; null when the slug is already taken.</summary>
    Task<ApplicationInfo?> CreateAsync(string slug, string name, CancellationToken cancellationToken = default);
}

// Reads and writes applications.applications as egx_applications (shared-tables.sql). The
// registry is consulted before any Application scope exists, so it is grant-isolated, not
// RLS-isolated. The connection string is read lazily so composing the host never requires
// database configuration.
internal sealed class ApplicationsModule(Func<string> connectionString) : IApplications
{
    private string? resolved;

    public Task SaveDraft(Guid applicationId, string draft) => throw new NotImplementedException();
    public Task Publish(Guid applicationId) => throw new NotImplementedException();
    public Task Rollback(Guid applicationId) => throw new NotImplementedException();
    public Task<Guid?> ResolveActiveRelease(Guid applicationId) => throw new NotImplementedException();

    public async Task<ApplicationInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, slug, name FROM applications.applications WHERE slug = $1", connection);
        cmd.Parameters.AddWithValue(slug);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ApplicationInfo(reader.GetGuid(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    public async Task<ApplicationInfo?> CreateAsync(
        string slug, string name, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO applications.applications (slug, name) VALUES ($1, $2)
            ON CONFLICT (slug) DO NOTHING
            RETURNING id
            """,
            connection);
        cmd.Parameters.AddWithValue(slug);
        cmd.Parameters.AddWithValue(name);
        var id = await cmd.ExecuteScalarAsync(cancellationToken);
        return id is Guid applicationId ? new ApplicationInfo(applicationId, slug, name) : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        resolved ??= connectionString();
        var connection = new NpgsqlConnection(resolved);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}

public static class ApplicationsModuleRegistration
{
    public static IServiceCollection AddApplicationsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IApplications>(sp => new ApplicationsModule(() => connectionString(sp)));
}
