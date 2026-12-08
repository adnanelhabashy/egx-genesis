namespace EgxGenesis.Worker;

internal static class Program
{
    public static Task Main(string[] args) => args is ["migrate-workflows", .. var options]
        ? WorkerHost.MigrateWorkflowsAsync(options)
        : WorkerHost.Build(args).RunAsync();
}
