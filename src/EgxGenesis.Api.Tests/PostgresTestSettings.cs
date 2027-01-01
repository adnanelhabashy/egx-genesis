// Several suites reset PostgreSQL roles, grants and shared tables, which touch shared
// catalog rows; a named collection serializes them so their fixtures never race. Other
// test classes run in parallel as usual.
[CollectionDefinition("Postgres", DisableParallelization = true)]
public sealed class PostgresCollection;

internal static class PostgresTestSettings
{
    // Every test connection string ends with this (#566). Npgsql keeps an idle connection for
    // five minutes, so finished test classes held most of the server's 100 slots and a later
    // class failed with 53300. Seconds are enough to reuse a connection within one class.
    public const string ShortIdle = ";Connection Idle Lifetime=3;Connection Pruning Interval=1";

    // Throwaway development credentials from compose.yml.
    public const string AdminConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis" + ShortIdle;
    public const string DeployConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx_deploy;Password=egx-deploy-dev-only;Database=egx_genesis" + ShortIdle;
    public const string DdlConnectionString =
        "Host=127.0.0.1;Port=5432;Username=egx_ddl;Password=egx-ddl-dev-only;Database=egx_genesis" + ShortIdle;
}
