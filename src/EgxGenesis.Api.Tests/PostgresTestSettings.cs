// Several suites reset PostgreSQL roles, grants and shared tables, which touch shared
// catalog rows; a named collection serializes them so their fixtures never race. Other
// test classes run in parallel as usual.
[CollectionDefinition("Postgres", DisableParallelization = true)]
public sealed class PostgresCollection;

internal static class PostgresTestSettings
{
    // Throwaway development credentials from compose.yml.
    public const string AdminConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis";
    public const string DeployConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=egx_genesis";
    public const string DdlConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx_ddl;Password=egx-ddl-dev-only;Database=egx_genesis";
}
