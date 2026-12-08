// Several suites reset PostgreSQL roles, grants and shared tables, which touch shared
// catalog rows; a named collection serializes them so their fixtures never race. Other
// test classes run in parallel as usual.
[CollectionDefinition("Postgres", DisableParallelization = true)]
public sealed class PostgresCollection;

internal static class PostgresTestSettings
{
    // Throwaway development credentials from compose.yml.
    public const string AdminConnectionString =
        "Host=localhost;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis";
}
