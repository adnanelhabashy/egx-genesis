namespace EgxGenesis.Worker;

internal static class Program
{
    public static Task Main(string[] args) => args switch
    {
        ["migrate", .. var options] => WorkerHost.MigrateDatabaseAsync(options),
        ["migrate-workflows", .. var options] => WorkerHost.MigrateWorkflowsAsync(options),
        _ => WorkerHost.Build(args).RunAsync(),
    };
}
