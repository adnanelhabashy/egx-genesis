using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.StudioHost;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Npgsql;

namespace EgxGenesis.Api.Tests.Studio;

public sealed class StudioFixture : IAsyncLifetime
{
    private X509Certificate2 certificate = null!;
    private WebApplication studio = null!;

    public BffLoginFixture Bff { get; } = new();
    public ApplicationInfo ApplicationA { get; private set; } = null!;
    public ApplicationInfo ApplicationB { get; private set; } = null!;
    public IAccess Access => Bff.Factory.Services.GetRequiredService<IAccess>();
    public IServiceProvider StudioServices => studio.Services;
    public int StudioPort { get; private set; }
    public StudioHostOptions Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Bff.InitializeAsync();
        await MigrateWorkflowsAsync();

        var applications = Bff.Factory.Services.GetRequiredService<IApplications>();
        ApplicationA = (await applications.CreateAsync(NewSlug("a"), "Studio A"))!;
        ApplicationB = (await applications.CreateAsync(NewSlug("b"), "Studio B"))!;
        await Bff.Realm.AllowOriginAsync(BffOrigin(ApplicationA));
        await Bff.Realm.AllowOriginAsync(BffOrigin(ApplicationB));

        certificate = CreateCertificate();
        Options = new StudioHostOptions(
            Bff.Realm.Authority,
            "elsa-studio",
            "elsa-studio-dev-only",
            BffLoginFixture.PlatformDomain,
            ModuleSchemaFixture.ConnectionStringFor("applications"),
            ModuleSchemaFixture.ConnectionStringFor("access"),
            ModuleSchemaFixture.ConnectionStringFor("records"),
            ModuleSchemaFixture.ConnectionStringFor("workflows"),
            "egx-api",
            certificate,
            ReportingConnectionString: ModuleSchemaFixture.ConnectionStringFor("reporting"));
        studio = StudioHostFactory.Create(Options, ["--environment=Development"], services =>
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = StudioTransport())));
        await studio.StartAsync();
        var address = new Uri(studio.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        StudioPort = address.Port;
        using (var direct = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
        }))
        try
        {
            using var health = await direct.GetAsync(new Uri(address, "/healthz"));
            health.EnsureSuccessStatusCode();
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"Studio health probe failed at {address}.", exception);
        }
        await Bff.Realm.ConfigureStudioClientAsync([StudioOrigin(ApplicationA), StudioOrigin(ApplicationB)]);
        using (var browser = CreateStudioBrowser())
        using (var health = await browser.GetAsync(new Uri(StudioOrigin(ApplicationA), "/healthz")))
            health.EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (studio is not null)
        {
            await studio.StopAsync();
            await studio.DisposeAsync();
        }
        certificate?.Dispose();
        await Bff.DisposeAsync();
    }

    public Uri StudioOrigin(ApplicationInfo application, int? studioPort = null) =>
        Origin(application, studioPort ?? StudioPort);
    public Uri BffOrigin(ApplicationInfo application) => Origin(application, null);
    /// <summary>#358: the Studio's design API answers on the platform domain alone.</summary>
    public Uri PlatformOrigin => new($"https://{BffLoginFixture.PlatformDomain}");

    public HttpClient CreateStudioBrowser() => Bff.CreateBrowser(StudioTransport());

    public async Task LoginStudioAsync(HttpClient browser, ApplicationInfo application,
        string username = KeycloakRealm.Username, string password = KeycloakRealm.UserPassword)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(StudioOrigin(application), "/authentication/login?returnUrl=%2F"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn, $"Studio login as {username} did not complete.");
    }

    public async Task LoginPlatformAsync(HttpClient browser,
        string username = KeycloakRealm.Username, string password = KeycloakRealm.UserPassword)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser,
            new Uri(PlatformOrigin, "/bff/login"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn, $"Platform login as {username} did not complete.");
    }

    public Task<string> UserTokenAsync(string username = KeycloakRealm.Username,
        string password = KeycloakRealm.UserPassword) =>
        Bff.Realm.UserTokenAsync(username, password, "elsa-studio", "elsa-studio-dev-only");

    public async Task<HttpResponseMessage> SendApiAsync(ApplicationInfo application, string? token,
        HttpMethod method, string path, object? body = null, string? tenantHeader = null)
    {
        using var client = new HttpClient(StudioTransport());
        using var request = new HttpRequestMessage(method,
            new Uri(StudioOrigin(application), "/elsa/api" + path));
        if (token is not null)
            request.Headers.Authorization = new("Bearer", token);
        if (tenantHeader is not null)
            request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantHeader);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        else if (method == HttpMethod.Post)
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    public Task<HttpResponseMessage> SaveDraftAsync(ApplicationInfo application, string token,
        string name, string? definitionId = null, bool publish = false, string? tenantHeader = null) =>
        SendApiAsync(application, token, HttpMethod.Post, "/workflow-definitions", new
        {
            model = new { name, definitionId, toolVersion = "3.7" },
            publish,
        }, tenantHeader);

    public async Task<HttpResponseMessage> PublishInternalAsync(ApplicationInfo application, string? token,
        int? studioPort = null)
    {
        using var client = new HttpClient(StudioTransport());
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(StudioOrigin(application, studioPort), "/internal/workflows/publish"))
        {
            Content = JsonContent.Create(new { applicationId = application.Id }),
        };
        if (token is not null)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    public Task<string> InternalTokenAsync() =>
        Bff.Realm.ClientCredentialsTokenAsync(KeycloakRealm.PlatformInternalClientId,
            KeycloakRealm.PlatformInternalClientSecret);

    public WebApplicationFactory<Program> CreateBffHost(int? studioPort = null) => Bff.CreateHost(new Dictionary<string, string?>
    {
        ["Platform:StudioUrl"] = $"https://127.0.0.1:{studioPort ?? StudioPort}",
    }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        services.AddHttpClient(WorkflowReleaseClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            })));

    public async Task RemoveMembershipAsync(ApplicationInfo application, Guid userId)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2", connection);
        command.Parameters.AddWithValue(application.Id);
        command.Parameters.AddWithValue(userId);
        await command.ExecuteNonQueryAsync();
    }

    public Task<Guid> UserIdAsync(string username = KeycloakRealm.Username) => Bff.Realm.GetUserIdAsync(username);

    public static JsonElement Definition(JsonDocument document) =>
        document.RootElement.TryGetProperty("workflowDefinition", out var definition)
            ? definition
            : document.RootElement;

    private SocketsHttpHandler StudioTransport() => new()
    {
        AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
        ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket.Client, ownsSocket: true);
        },
    };

    private static async Task MigrateWorkflowsAsync()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add(typeof(WorkerHost).Assembly.Location);
        start.ArgumentList.Add("migrate-workflows");
        start.ArgumentList.Add($"--Workflows:ConnectionString={PostgresTestSettings.AdminConnectionString}");
        start.ArgumentList.Add("--Workflows:RuntimeRole=egx_workflows");
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
    }

    private static Uri Origin(ApplicationInfo application, int? port) => new UriBuilder(
        "https", $"{application.Slug}.{BffLoginFixture.PlatformDomain}", port ?? -1).Uri;

    private static string NewSlug(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=elsa-studio-test", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null);
    }
}
