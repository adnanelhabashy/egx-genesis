internal static class PostgresTestSettings
{
    // Throwaway development credentials from compose.yml.
    public const string AdminConnectionString =
        "Host=localhost;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis";
}
