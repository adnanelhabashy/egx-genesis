using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Persistence.EFCore;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Features.Services;
using Elsa.Scheduling;
using Elsa.Scheduling.Quartz.EFCore.PostgreSql;
using Elsa.Scheduling.Quartz.Features;
using Elsa.Tenants.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Stores;
using Elsa.Workflows.Runtime.Distributed.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Medallion.Threading.Postgres;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Plugins;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace EgxGenesis.Modules.Workflows;

public static class WorkflowEngineRegistration
{
    public static void AddWorkflowEngine(this IServiceCollection services, string connection,
        TimeSpan? lockAcquisitionTimeout = null)
    {
        // Human Tasks belong to the platform (ADR-0013). Elsa's User Tasks feature is never registered.
        var plugins = PluginRegistry.Discover(Path.Combine(AppContext.BaseDirectory, "plugins"));
        services.AddElsa(elsa =>
        {
            elsa.UseTenants();
            UsePersistentWorkflows(elsa, connection, distributed: true, lockAcquisitionTimeout);
            elsa.UseScheduling(scheduling => scheduling.UseQuartzScheduler());
            elsa.UseQuartz(quartz => quartz.UsePostgreSql(connection, useClustering: true));
            elsa.AddPlatformActivities();
            elsa.AddPluginActivities(plugins);
        });
        // The pinned Quartz provider always registers a startup migration. The deployment
        // applies migrations separately so the worker's database role can stay DML-only.
        var quartzMigration = services.Single(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(RunMigrationsHostedService<PostgreSqlQuartzDbContext>));
        services.Remove(quartzMigration);
        services.AddScoped<IWorkflowEngine, WorkflowEngine>();
        services.AddScoped<IWorkflowResumeProcessor>(sp =>
            new WorkflowResumeProcessor(connection, sp));
    }

    public static void AddWorkflowDesignHost(this IServiceCollection services, string connection,
        Action<IModule> configure)
    {
        var plugins = PluginRegistry.Discover(Path.Combine(AppContext.BaseDirectory, "plugins"));
        services.AddElsa(elsa =>
        {
            UsePersistentWorkflows(elsa, connection, distributed: false);
            // Registers Timer/Cron activity types so Publish can reject scheduled starts (#210).
            elsa.UseScheduling(_ => { });
            elsa.AddPlatformActivities();
            elsa.AddPluginActivities(plugins);
            configure(elsa);
        });
        services.AddScoped<IWorkflowReleasePublisher, WorkflowReleasePublisher>();
        services.AddScoped<IWorkflowReviewReader, WorkflowReviewReader>();
    }

    private static void UsePersistentWorkflows(IModule elsa, string connection, bool distributed,
        TimeSpan? lockAcquisitionTimeout = null)
    {
        elsa.UseWorkflowManagement(management =>
            {
                management.UseEntityFrameworkCore(ef =>
                {
                    ef.UsePostgreSql(connection);
                    ef.RunMigrations = false;
                });
                management.UseCache();
            })
            .UseWorkflowRuntime(runtime =>
            {
                runtime.UseEntityFrameworkCore(ef =>
                {
                    ef.UsePostgreSql(connection);
                    ef.RunMigrations = false;
                });
                if (distributed)
                {
                    runtime.UseDistributedRuntime();
                    runtime.DistributedLockProvider = _ => new PostgresDistributedSynchronizationProvider(connection);
                    runtime.DistributedLockingOptions = options =>
                        options.LockAcquisitionTimeout = lockAcquisitionTimeout ?? TimeSpan.FromSeconds(10);
                }
            });
    }
}

public interface IWorkflowEngine
{
    /// <summary>Migrates the Elsa and Quartz schemas, then grants the workers' runtime role
    /// DML on them (#154), so no manual GRANT step follows a migration.</summary>
    Task MigrateAsync(string runtimeRole);
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
    Task RefreshDefinitionsAsync(CancellationToken cancellationToken);
    Task RefreshDefinitionsAsync(Guid applicationId, CancellationToken cancellationToken);
}

internal sealed class WorkflowEngine(IServiceProvider services) : IWorkflowEngine
{
    public async Task MigrateAsync(string runtimeRole)
    {
        // A role name can't be a bind parameter in GRANT, so it must be a plain identifier.
        if (!System.Text.RegularExpressions.Regex.IsMatch(runtimeRole, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException($"'{runtimeRole}' is not a valid PostgreSQL role name.", nameof(runtimeRole));
        await MigrateAsync<ManagementElsaDbContext>();
        await MigrateAsync<RuntimeElsaDbContext>();
        await MigrateAsync<PostgreSqlQuartzDbContext>();

        var factory = services.GetRequiredService<IDbContextFactory<ManagementElsaDbContext>>();
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync($"""
            GRANT USAGE ON SCHEMA "Elsa", quartz TO {runtimeRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "Elsa", quartz TO {runtimeRole};
            GRANT USAGE ON ALL SEQUENCES IN SCHEMA "Elsa", quartz TO {runtimeRole};
            """);
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        var scheduler = await services.GetRequiredService<ISchedulerFactory>().GetScheduler(cancellationToken);
        return scheduler.IsStarted && !scheduler.InStandbyMode;
    }

    public async Task RefreshDefinitionsAsync(CancellationToken cancellationToken)
    {
        var cache = services.GetRequiredService<IWorkflowDefinitionCacheManager>();
        await cache.Cache.TriggerTokenAsync(typeof(CachingWorkflowDefinitionStore).FullName!, cancellationToken);
        var store = services.GetRequiredService<IWorkflowDefinitionStore>();
        var definitions = await store.FindSummariesAsync(new WorkflowDefinitionFilter(), cancellationToken);
        foreach (var definitionId in definitions.Select(definition => definition.DefinitionId).Distinct())
            await cache.EvictWorkflowDefinitionAsync(definitionId, cancellationToken);
    }
    public async Task RefreshDefinitionsAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        await RefreshDefinitionsAsync(cancellationToken);
        var applications = services.GetRequiredService<IApplications>();
        var pins = await applications.GetActiveReleaseWorkflowsAsync(applicationId, cancellationToken);
        await using var tenant = services.GetRequiredService<ITenantScopeFactory>().CreateScope(new Tenant
        {
            Id = applicationId.ToString(),
            Name = applicationId.ToString(),
        });
        var cache = tenant.ServiceProvider.GetRequiredService<IWorkflowDefinitionCacheManager>();
        foreach (var definitionId in pins.Select(pin => pin.DefinitionId).Distinct())
            await cache.EvictWorkflowDefinitionAsync(definitionId, cancellationToken);
    }

    private async Task MigrateAsync<T>() where T : DbContext
    {
        var factory = services.GetRequiredService<IDbContextFactory<T>>();
        await using var context = await factory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
    }
}
