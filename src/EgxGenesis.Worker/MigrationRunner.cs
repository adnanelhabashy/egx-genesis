using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace EgxGenesis.Worker;

public static class MigrationRunner
{
    public static async Task ApplyAsync(
        string connectionString,
        string migrationsDirectory = "docker/postgres/migrations")
    {
        if (!Directory.Exists(migrationsDirectory))
            migrationsDirectory = Path.Combine(AppContext.BaseDirectory, "migrations");
        var files = Directory.GetFiles(migrationsDirectory, "*.sql")
            .Select(path => new MigrationFile(path, Version(path)))
            .OrderBy(file => file.Number)
            .ToArray();
        if (files.Select(file => file.Number).Distinct().Count() != files.Length)
            throw new InvalidOperationException("Migration versions must be unique.");

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var role = new NpgsqlCommand("SET ROLE egx_migrator", conn))
            await role.ExecuteNonQueryAsync();
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_lock(580002)", conn))
            await takeLock.ExecuteNonQueryAsync();
        try
        {
            await using (var ledger = new NpgsqlCommand("""
                CREATE TABLE IF NOT EXISTS platform.schema_migrations (
                    version integer PRIMARY KEY,
                    checksum text NOT NULL,
                    applied_at timestamptz NOT NULL DEFAULT now()
                );
                ALTER TABLE platform.schema_migrations OWNER TO egx_migrator;
                REVOKE ALL ON platform.schema_migrations FROM PUBLIC;
                """, conn))
                await ledger.ExecuteNonQueryAsync();

            foreach (var file in files)
            {
                await file.LoadAsync();
                await using var lookup = new NpgsqlCommand(
                    "SELECT checksum FROM platform.schema_migrations WHERE version = @version", conn);
                lookup.Parameters.AddWithValue("version", file.Number);
                var applied = (string?)await lookup.ExecuteScalarAsync();
                if (applied is not null && !string.Equals(applied, file.Checksum, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Checksum mismatch for {file.Name}.");
                file.Applied = applied is not null;
            }

            foreach (var file in files.Where(file => !file.Applied))
            {
                MigrationGuard.Reject(file.Name, file.Sql!);
                await using var transaction = await conn.BeginTransactionAsync();
                await using (var apply = new NpgsqlCommand(file.Sql, conn, transaction))
                    await apply.ExecuteNonQueryAsync();
                await using (var insert = new NpgsqlCommand(
                    "INSERT INTO platform.schema_migrations (version, checksum) VALUES (@version, @checksum)",
                    conn, transaction))
                {
                    insert.Parameters.AddWithValue("version", file.Number);
                    insert.Parameters.AddWithValue("checksum", file.Checksum!);
                    await insert.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }
        }
        finally
        {
            await using var releaseLock = new NpgsqlCommand("SELECT pg_advisory_unlock(580002)", conn);
            await releaseLock.ExecuteNonQueryAsync();
        }
    }

    private static int Version(string path)
    {
        var name = Path.GetFileName(path);
        var prefix = name.Split('_', 2)[0];
        return int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new InvalidOperationException($"Migration file has no numeric prefix: {name}");
    }

    private sealed class MigrationFile(string path, int number)
    {
        public int Number { get; } = number;
        public string Name { get; } = Path.GetFileName(path);
        public string? Checksum { get; private set; }
        public string? Sql { get; private set; }
        public bool Applied { get; set; }

        public async Task LoadAsync()
        {
            Sql = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
            Checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Sql)));
        }
    }
}
