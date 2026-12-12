using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

public interface IUserPreferencesStore
{
    Task<string?> GetLanguageAsync(Guid userId, CancellationToken cancellationToken = default);
    Task SetLanguageAsync(Guid userId, string language, CancellationToken cancellationToken = default);
}

/// <summary>Stores each user's UI language in <c>access.user_preferences</c> under RLS (#180).</summary>
public sealed class PostgresUserPreferencesStore(NpgsqlDataSource source) : IUserPreferencesStore
{
    public async Task<string?> GetLanguageAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetUserAsync(connection, transaction, userId, cancellationToken);

        await using var command = new NpgsqlCommand(
            "SELECT language FROM access.user_preferences WHERE user_id = $1", connection, transaction);
        command.Parameters.AddWithValue(userId);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result as string;
    }

    public async Task SetLanguageAsync(Guid userId, string language, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetUserAsync(connection, transaction, userId, cancellationToken);

        await using var command = new NpgsqlCommand(
            """
            INSERT INTO access.user_preferences (user_id, language) VALUES ($1, $2)
            ON CONFLICT (user_id) DO UPDATE SET language = $2, updated_at = now()
            """, connection, transaction);
        command.Parameters.AddWithValue(userId);
        command.Parameters.AddWithValue(language);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task SetUserAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid userId, CancellationToken cancellationToken)
    {
        await using var declare = new NpgsqlCommand("SELECT set_config('app.user_id', $1, true)", connection, transaction);
        declare.Parameters.AddWithValue(userId.ToString());
        await declare.ExecuteNonQueryAsync(cancellationToken);
    }
}

public static class UserPreferencesRegistration
{
    public static IServiceCollection AddUserPreferencesStore(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString) =>
        services.AddSingleton<IUserPreferencesStore>(sp =>
            new PostgresUserPreferencesStore(NpgsqlDataSource.Create(connectionString(sp))));
}
