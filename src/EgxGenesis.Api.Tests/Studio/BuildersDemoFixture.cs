using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Studio;

/// <summary>
/// #107: the BFF on a real HTTPS listener (Chromium cannot reach the in-memory server) and a real
/// Worker, both in this process, against the disposable realm. It seeds only what a platform Admin
/// would: Applications, Memberships, role grants, users and Business Records.
/// </summary>
public sealed class BuildersDemoFixture : IAsyncLifetime
{
    public const string ApplicationName = "Builders demo";

    private readonly SharedTablesFixture tables = new();
    private X509Certificate2? certificate;
    private WebApplication? worker;
    private WebApplicationFactory<Program>? host;

    public BffLoginFixture Bff { get; } = new();
    public ApplicationInfo ApplicationA { get; private set; } = null!;
    public int Port { get; private set; }
    public Uri PlatformOrigin => new($"https://{BffLoginFixture.PlatformDomain}:{Port}");

    public async Task InitializeAsync()
    {
        await Bff.InitializeAsync();
        await tables.ResetDataAsync();
        await Bff.Realm.CreateUserAsync(KeycloakRealm.ViewerUsername, "Mona Said", KeycloakRealm.ViewerPassword);

        await EnsureWebBuildAsync();
        var workerUrl = await StartWorkerAsync();
        Port = FreePort();
        certificate = CreateCertificate();
        host = Bff.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = workerUrl.ToString(),
            ["Platform:PublicPort"] = Port.ToString(),
        });
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, Port,
            listen => listen.UseHttps(certificate)));
        host.StartServer();
        await Bff.Realm.AllowOriginAsync(PlatformOrigin);

        ApplicationA = await CreateApplicationAsync(ApplicationName);
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (host is not null)
                await host.DisposeAsync();
            if (worker is not null)
            {
                await worker.StopAsync();
                await worker.DisposeAsync();
            }
            certificate?.Dispose();
            // Also drops the Managed Tables this class created.
            await tables.ResetDataAsync();
        }
        finally
        {
            await Bff.DisposeAsync();
        }
    }

    public Uri RuntimeOrigin(ApplicationInfo application) =>
        new($"https://{application.Slug}.{BffLoginFixture.PlatformDomain}:{Port}");

    /// <summary>An Application where amira.hassan is Creator, Reviewer and <c>operations</c>, and
    /// mona.said is a plain member with <c>viewer</c>. Publish fills both roles from their
    /// Definitions and keeps the grants (#174).</summary>
    public async Task<ApplicationInfo> CreateApplicationAsync(string name)
    {
        var services = host!.Services;
        var access = services.GetRequiredService<IAccess>();
        var application = (await services.GetRequiredService<IApplications>()
            .CreateAsync("demo" + Guid.NewGuid().ToString("N")[..10], name))!;
        await Bff.Realm.AllowOriginAsync(RuntimeOrigin(application));
        var amira = await Bff.Realm.GetUserIdAsync(KeycloakRealm.Username);
        var mona = await Bff.Realm.GetUserIdAsync(KeycloakRealm.ViewerUsername);
        await access.GrantMembershipAsync(application.Id, amira, creator: true, reviewer: true);
        await access.GrantMembershipAsync(application.Id, mona, creator: false, reviewer: false);
        await access.DefineRoleAsync(application.Id, "operations");
        await access.DefineRoleAsync(application.Id, "viewer");
        await access.GrantRoleToUserAsync(application.Id, "operations", amira);
        await access.GrantRoleToUserAsync(application.Id, "viewer", mona);
        return application;
    }

    /// <summary>One row the Grid's filter keeps and one it must hide.</summary>
    public async Task SeedRecordsAsync(ApplicationInfo application) =>
        await tables.AdminExecuteAsync(
            $"""
            INSERT INTO "app_{application.Slug}"."PurchaseRequest"
                (id, application_id, data_model_version, amount, reason, status)
            VALUES (gen_random_uuid(), '{application.Id}', 1, 1000, 'Disclosure request', 'pending'),
                   (gen_random_uuid(), '{application.Id}', 1, 250, 'Office chairs', 'approved')
            """);

    /// <summary>The rows in the Entity's Managed Table (#503).</summary>
    public async Task<long> CountPurchaseRequestsAsync(ApplicationInfo application) =>
        (await tables.AdminQueryAsync($"""SELECT count(*) FROM "app_{application.Slug}"."PurchaseRequest" """,
            (NpgsqlDataReader reader) => reader.GetInt64(0))).Single();

    public Task<IReadOnlyList<int>> ReleasesAsync(ApplicationInfo application) =>
        tables.AdminQueryAsync(
            "SELECT release_no FROM applications.releases WHERE application_id = $1 ORDER BY release_no",
            (NpgsqlDataReader reader) => reader.GetInt32(0), application.Id);

    /// <summary>A signed-in browser session over HTTP, for the API test.</summary>
    public async Task<HttpClient> LoginAsync(Uri origin, string username, string password)
    {
        var browser = Bff.CreateBrowser(LoopbackTransport());
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn, $"Login as {username} on {origin} did not complete.");
        return browser;
    }

    public static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
        }
    }

    // The BFF serves the built Studio and Runtime from web/dist, looked up when it starts.
    private static async Task EnsureWebBuildAsync()
    {
        if (File.Exists(Path.Combine(RepoRoot, "web", "dist", "studio.html")))
            return;
        using var build = Process.Start(new ProcessStartInfo("npm", ["run", "build", "--prefix", "web"])
        {
            WorkingDirectory = RepoRoot,
        })!;
        await build.WaitForExitAsync();
        Assert.True(build.ExitCode == 0, "npm run build failed");
    }

    private async Task<Uri> StartWorkerAsync()
    {
        // The Elsa schema is migrated once per database; the Worker hosts Elsa like production.
        await WorkerHost.MigrateWorkflowsAsync(
        [
            $"--Workflows:ConnectionString={PostgresTestSettings.AdminConnectionString}",
            "--Workflows:RuntimeRole=egx_workflows",
        ]);
        static string Pooled(string module) =>
            ModuleSchemaFixture.ConnectionStringFor(module) + ";Maximum Pool Size=5";
        worker = WorkerHost.Build(
        [
            $"--Workflows:ConnectionString={Pooled("workflows")}",
            $"--Applications:ConnectionString={Pooled("applications")}",
            $"--Applications:AppConnectionString={Pooled("app")}",
            $"--Access:ConnectionString={Pooled("access")}",
            $"--Records:ConnectionString={Pooled("records")}",
            $"--Endpoints:ConnectionString={Pooled("app")}",
            $"--Audit:ConnectionString={Pooled("audit")}",
            $"--Integrations:ConnectionString={Pooled("integrations")}",
            $"--Auth:Authority={Bff.Realm.Authority}",
            "--Auth:RequireHttpsMetadata=false",
            "--Platform:RuntimeAudience=egx-api",
            $"--Platform:DdlConnectionString={PostgresTestSettings.DdlConnectionString}",
            "--Logging:LogLevel:Default=Warning",
        ]);
        await worker.StartAsync();
        return new Uri(worker.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    // The BFF must know its public port before it starts, so the port is chosen here.
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // Every *.egx.test name lands on the loopback listener, as Chromium's resolver rule does.
    private static SocketsHttpHandler LoopbackTransport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=builders-demo-test", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
    }
}
