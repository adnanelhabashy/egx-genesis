using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;
using EgxGenesis.Pages;
using EgxGenesis.Persistence;
using EgxGenesis.Plugins;
using Npgsql;
using PersistenceSecretStore = EgxGenesis.Persistence.ISecretStore;

namespace EgxGenesis.Worker;

public static class WorkerHost
{
    public static async Task MigrateDatabaseAsync(string[] args)
    {
        await using var app = Build(args);
        // Module schemas must exist before the runner reaches the migrations that use them.
        // Only the Platform DDL login can create a schema on an existing database (the deploy
        // path runs `worker migrate`; bootstrap.sql runs only at initdb), so the ensure step
        // lives here, ahead of MigrationRunner.
        await EnsureModuleSchemasAsync(app.Configuration);
        var connectionString = app.Configuration["Migrations:ConnectionString"]
            ?? throw new InvalidOperationException("Migrations:ConnectionString is required for migrations.");
        await MigrationRunner.ApplyAsync(
            connectionString,
            app.Configuration["Migrations:Directory"] ?? "docker/postgres/migrations");
        var workflowConnection = app.Configuration["Migrations:WorkflowsConnectionString"];
        await MigrateWorkflowsAsync(string.IsNullOrWhiteSpace(workflowConnection)
            ? args
            : [.. args, $"--Workflows:ConnectionString={workflowConnection}"]);
    }

    /// <summary>The schema for the email designer (T11): created by the DDL login because the
    /// migration runner's egx_deploy/egx_migrator roles cannot create schemas on an existing
    /// database (CREATE ON DATABASE is deliberately limited to egx_ddl). Idempotent; bootstrap
    /// does the same at initdb so fresh databases take the same path.</summary>
    public static async Task EnsureModuleSchemasAsync(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var ddlConnection = configuration["Platform:DdlConnectionString"];
        if (string.IsNullOrWhiteSpace(ddlConnection))
        {
            await Console.Error.WriteLineAsync(
                "Platform:DdlConnectionString is not configured; skipping the module-schema " +
                "ensure step (bootstrap.sql must have created the email schema).");
            return;
        }
        await using var conn = new NpgsqlConnection(ddlConnection);
        await conn.OpenAsync();
        // T24/#136: the schema stays owned by egx_ddl on databases that predate the fixed
        // bootstrap (fresh bootstrap owns it by egx_migrator). Grant runtime USAGE directly
        // here because the migration runner cannot grant on a schema it does not own; the
        // conditional keeps a re-run safe when a fresh bootstrap already owns it by migrator.
        await using var ensure = new NpgsqlCommand(
            """
            CREATE SCHEMA IF NOT EXISTS email AUTHORIZATION egx_ddl;
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM pg_namespace
                           WHERE nspname = 'email' AND nspowner = 'egx_ddl'::regrole) THEN
                    EXECUTE 'GRANT ALL ON SCHEMA email TO egx_migrator WITH GRANT OPTION';
                    EXECUTE 'GRANT USAGE ON SCHEMA email TO egx_audit, egx_workflows';
                END IF;
            END $$;
            """, conn);
        await ensure.ExecuteNonQueryAsync();
    }

    public static async Task MigrateWorkflowsAsync(string[] args)
    {
        await using var app = Build(args);
        if (string.IsNullOrWhiteSpace(app.Configuration["Workflows:ConnectionString"]))
            throw new InvalidOperationException("Workflows:ConnectionString is required for migrations.");
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowEngine>()
            .MigrateAsync(app.Configuration["Workflows:RuntimeRole"] ?? "egx_workflows");
    }

    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddPlatformTelemetry(builder.Configuration, "egx-worker");
        // Same as the Api host: the Windows Event Log provider throws once disposed and Elsa's
        // timers can log after shutdown. Nothing reads that log.
        if (OperatingSystem.IsWindows())
            builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(_ => false);
        // This listener is private to the worker's Compose network. Local tests use an ephemeral port.
        builder.WebHost.UseUrls(builder.Configuration["Workflows:ListenUrl"] ?? "http://127.0.0.1:0");
        builder.Services
            .AddApplicationsModule(sp => sp.GetRequiredService<IConfiguration>()["Applications:ConnectionString"]
                ?? throw new InvalidOperationException("Applications:ConnectionString is required (Application registry, ADR-0020)."),
                pageComponents: ComponentRegistry.FromUrlAllowlist(builder.Configuration["Pages:UrlAllowlist"]))
            .AddAccessModule(sp => sp.GetRequiredService<IConfiguration>()["Access:ConnectionString"]
                ?? throw new InvalidOperationException("Access:ConnectionString is required (Membership, ADR-0015)."))
            .AddRecordsModule(sp => sp.GetRequiredService<IConfiguration>()["Records:ConnectionString"]
                ?? throw new InvalidOperationException("Records:ConnectionString is required (Business Records, ADR-0001)."))
            .AddWorkflowsModule(sp => sp.GetRequiredService<IConfiguration>()["Workflows:ConnectionString"]
                ?? throw new InvalidOperationException("Workflows:ConnectionString is required (Human Tasks, ADR-0013)."),
                sp => sp.GetRequiredService<IConfiguration>()["Applications:AppConnectionString"])
            .AddRulesModule()
            .AddIntegrationsModule(
                sp => sp.GetRequiredService<IConfiguration>()["Integrations:ConnectionString"]
                    ?? throw new InvalidOperationException(
                        "Integrations:ConnectionString is required (Data Operations, #93)."),
                sp => new OpenBaoSecretStore(
                    new Uri(sp.GetRequiredService<IConfiguration>()["Integrations:OpenBao:Url"]
                        ?? "http://127.0.0.1:8200"),
                    sp.GetRequiredService<IConfiguration>()["Integrations:OpenBao:Token"] ?? "",
                    TimeProvider.System,
                    int.TryParse(sp.GetRequiredService<IConfiguration>()["Integrations:SecretCacheSeconds"],
                        out var cacheSeconds) ? cacheSeconds : 30))
            .AddEndpointsModule(sp => sp.GetRequiredService<IConfiguration>()["Endpoints:ConnectionString"]
                ?? throw new InvalidOperationException("Endpoints:ConnectionString is required (Endpoint idempotency, #87)."))
            .AddAuditModule(sp => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
                ?? throw new InvalidOperationException("Audit:ConnectionString is required (audit trail, ADR-0023)."));
        RuleFunctionAdapter.RegisterFunctions();
        // #91: async Endpoint Executions run on the worker when the Endpoints store is configured.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Endpoints:ConnectionString"]))
            builder.Services.AddHostedService<ExecutionWorker>();
        // #89: /internal/releases/refresh accepts only the platform-internal Service Identity.
        builder.Services.AddServiceIdentityAuthentication(builder.Configuration);
        // #166: resolve "the requester's manager" during a Human Task. Secrets by reference.
        builder.Services.AddSingleton<PersistenceSecretStore, ConfigurationSecretStore>();
        builder.Services.AddDirectory(builder.Configuration);
        // #82: a relay email follows the recipient's stored UI language; the payload's
        // language is the fallback when the user has none.
        builder.Services.AddUserPreferencesStore(sp => builder.Configuration["Access:ConnectionString"]!);
        builder.Services.AddSingleton(TimeProvider.System);
        // ADR-0061: a Workflow's Human Tasks open here, so the approval link is issued here too.
        builder.Services.AddEmailApprovals();
        builder.Services.AddSingleton<IRelaySender>(sp => new SmtpRelaySender(
            builder.Configuration["Outbox:RelayHost"] ?? "",
            builder.Configuration.GetValue("Outbox:RelayPort", 587),
            builder.Configuration["Outbox:FromAddress"] ?? "",
            builder.Configuration["Outbox:RelayUsername"],
            builder.Configuration["Outbox:RelayPasswordSecret"],
            sp.GetRequiredService<PersistenceSecretStore>()));
        builder.Services.AddHostedService<Worker>();
        builder.Services.AddHostedService<AuditJobs>();
        builder.Services.AddHostedService<OutboxWorker>();
        builder.Services.AddHostedService<KeycloakStatusListener>();
        // #87: expired idempotency rows are deleted across Applications by egx_retention.
        if (builder.Configuration["Endpoints:RetentionConnectionString"] is { Length: > 0 } retentionConnection)
        {
            builder.Services.AddSingleton<IIdempotencyRetention>(_ => new IdempotencyRetention(retentionConnection));
            builder.Services.AddHostedService<IdempotencyRetentionJob>();
        }
        // #79/ADR-0028: only a host configured with the object store and the scanner runs the
        // scan worker; the API reserves and serves, the worker scans.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Attachments:Endpoint"]))
        {
            builder.Services.AddSingleton<IAttachmentStore>(_ => new S3AttachmentStore(new AttachmentStoreOptions(
                new Uri(builder.Configuration["Attachments:Endpoint"]!),
                builder.Configuration["Attachments:Bucket"] ?? "egx-attachments",
                builder.Configuration["Attachments:Region"] ?? "us-east-1",
                builder.Configuration["Attachments:AccessKey"] ?? "",
                builder.Configuration["Attachments:SecretKey"] ?? "")));
            builder.Services.AddSingleton<IAttachmentScanner>(sp => new ClamAvAttachmentScanner(
                builder.Configuration["Attachments:ClamAvHost"] ?? "127.0.0.1",
                builder.Configuration.GetValue("Attachments:ClamAvPort", 3310),
                TimeSpan.FromSeconds(builder.Configuration.GetValue("Attachments:ClamAvTimeoutSeconds", 15)),
                sp.GetRequiredService<ILogger<ClamAvAttachmentScanner>>()));
            builder.Services.AddHostedService<AttachmentScanWorker>();
            // The worker opens Human Tasks, and an approval email pins the PDF to sign.
            builder.Services.AddDocumentStore(
                sp => sp.GetRequiredService<IConfiguration>()["Records:ConnectionString"]
                    ?? throw new InvalidOperationException("Records:ConnectionString is required (Business Records, ADR-0001)."),
                (sp, key) => sp.GetRequiredService<IConfiguration>()[key]);
            // ADR-0059: the clean-only document push, backfill, retention and search-readiness
            // checks need an archive to push to.
            if (!string.IsNullOrWhiteSpace(builder.Configuration["Mayan:BaseUrl"]))
                builder.Services.AddHostedService<DocumentPushWorker>();
        }
        // #242: the 90-day access review runs every hour (ADR-0041). It needs the Partner
        // store and the Partner-user Keycloak client; a focused test worker skips it.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Access:ConnectionString"])
            && !string.IsNullOrWhiteSpace(builder.Configuration["Auth:Authority"])
            && !string.IsNullOrWhiteSpace(builder.Configuration["Auth:ManageUsersClientId"]))
            builder.Services.AddHostedService<AccessReviewJob>();
        if (!string.IsNullOrWhiteSpace(builder.Configuration["Access:ConnectionString"]))
        {
            builder.Services.AddBffSessionStore(_ => builder.Configuration["Access:ConnectionString"]!);
            builder.Services.AddHostedService<BffSessionCleanupService>();
        }
        var connection = builder.Configuration["Workflows:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(connection))
        {
            // Lock contention is waited out on every Workflow Instance; tests shorten it.
            var lockTimeoutSeconds = int.TryParse(
                builder.Configuration["Workflows:LockAcquisitionTimeoutSeconds"], out var seconds)
                ? seconds
                : 10;
            builder.Services.AddWorkflowEngine(connection, TimeSpan.FromSeconds(lockTimeoutSeconds));
            // #178: the worker claims the reserved starts, sweeps abandoned ones and fires each
            // Entry Point cron. No ITenantsProvider here: Elsa 3.7.1's startup store populator
            // seeds every registered workflow per tenant, so a registry with thousands of
            // Applications costs O(applications) at every restart (the shared dev database's
            // 2404 Applications hung a cluster host past its 60s ready timeout). Starts create
            // the Application's Elsa tenant scope explicitly instead.
            builder.Services.AddHostedService<WorkflowReleaseSync>();
            builder.Services.AddHostedService<HumanTaskResumeWorker>();
            // #83: due reminders and escalations on the shared clock (#192).
            builder.Services.AddSingleton<IReminderWorker>(sp =>
                new ReminderWorker(() => connection, sp.GetRequiredService<IOutbox>()));
            builder.Services.AddHostedService<HumanTaskTimerWorker>();
            builder.Services.AddHostedService<EntryPointStartWorker>();
            builder.Services.AddHostedService<EntryPointStartReconcileWorker>();
            builder.Services.AddHostedService<EntryPointScheduleRegistrar>();
        }
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        // #98: Managed Table DDL through the platform-internal Service Identity.
        app.MapDdlEndpoints();
        if (!string.IsNullOrWhiteSpace(connection))
        {
            app.MapWorkflowRefresh();
            app.MapGet("/healthz", async (IWorkflowEngine engine, CancellationToken cancellationToken) =>
                await engine.IsReadyAsync(cancellationToken)
                    ? Results.Ok()
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable))
                .AllowAnonymous(); // #190 allowlist: health probes carry no credentials.
        }
        return app;
    }
}

// #87: hourly idempotency retention; disabled until Endpoints:RetentionConnectionString is set.
public sealed class IdempotencyRetentionJob(IIdempotencyRetention retention, ILogger<IdempotencyRetentionJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await retention.DeleteExpiredAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Idempotency retention iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
