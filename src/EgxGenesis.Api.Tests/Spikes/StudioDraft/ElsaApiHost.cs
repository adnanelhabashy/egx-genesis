using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using EgxGenesis.StudioHost;
using Elsa.Extensions;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes.StudioDraft;

/// <summary>
/// EGX design-time roles (ADR-0015) mapped to Elsa 3.7.1 permission strings, which
/// FastEndpoints enforces through "permissions" claims on the token. Nobody who logs
/// into Elsa Studio receives publish or retract: publishing happens only when a
/// platform service identity promotes a Release (ADR-0026, ADR-0035).
/// </summary>
internal static class ElsaPermissions
{
    // Elsa 3.7.1 permission strings, enforced by FastEndpoints through "permissions" claims.
    public const string ReadDefinitions = "read:workflow-definitions";
    public const string WriteDefinitions = "write:workflow-definitions";
    public const string PublishDefinitions = "publish:workflow-definitions";
    public const string RetractDefinitions = "retract:workflow-definitions";
}

internal static class EgxDesignPermissions
{
    public static readonly IReadOnlyDictionary<string, string[]> ByRole = new Dictionary<string, string[]>
    {
        ["creator"] = [ElsaPermissions.ReadDefinitions, ElsaPermissions.WriteDefinitions],
        ["reviewer"] = [ElsaPermissions.ReadDefinitions],
        ["admin"] = [ElsaPermissions.ReadDefinitions, ElsaPermissions.WriteDefinitions],
        ["release-service"] =
        [
            ElsaPermissions.ReadDefinitions, ElsaPermissions.WriteDefinitions, ElsaPermissions.PublishDefinitions, ElsaPermissions.RetractDefinitions,
        ],
    };
}

/// <summary>
/// Turns Keycloak realm roles into Elsa permissions at the API boundary; each host maps
/// only the roles it serves, so the production-like host grants nobody but the Release
/// service identity (ADR-0035: no design in production).
/// </summary>
internal sealed class EgxPermissionClaims(IReadOnlySet<string> rolesMappedByThisHost) : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is ClaimsIdentity identity)
        {
            var roles = KeycloakRealmRoles.Read(principal);
            foreach (var role in EgxDesignPermissions.ByRole.Keys.Where(rolesMappedByThisHost.Contains))
            {
                if (!roles.Contains(role))
                    continue;

                foreach (var permission in EgxDesignPermissions.ByRole[role])
                    identity.AddClaim(new Claim("permissions", permission));
            }
        }

        return Task.FromResult(principal);
    }
}

/// <summary>
/// The Elsa server the studio talks to: workflow management and runtime on PostgreSQL,
/// the definitions API behind Keycloak-issued bearer tokens.
/// </summary>
internal sealed class ElsaApiHost : IAsyncDisposable
{
    private readonly string databaseName;
    private readonly WebApplication app;

    private ElsaApiHost(string databaseName, WebApplication app, string baseUrl, string connectionString)
    {
        this.databaseName = databaseName;
        this.app = app;
        BaseUrl = baseUrl;
        ConnectionString = connectionString;
    }

    public string BaseUrl { get; }

    public string ConnectionString { get; }

    public string ApiUrl => $"{BaseUrl}/elsa/api";

    public static async Task<ElsaApiHost> StartAsync(string databaseName, string realmUrl, IReadOnlySet<string> mappedRoles)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString)
        {
            Database = databaseName,
        }.ConnectionString;

        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"create database {databaseName}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddElsa(elsa => elsa
            .UseWorkflowManagement(management => management.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connectionString)))
            .UseWorkflowRuntime(runtime => runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connectionString)))
            .UseWorkflowsApi());

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.Authority = realmUrl;
                jwt.RequireHttpsMetadata = false; // throwaway dev realm over http
                jwt.TokenValidationParameters = new() { ValidAudience = "egx-elsa-api" };
            });
        builder.Services.AddSingleton<IClaimsTransformation>(new EgxPermissionClaims(mappedRoles));
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<BlockSaveWithPublish>();
        app.UseWorkflowsApi();
        await app.StartAsync();

        var baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new ElsaApiHost(databaseName, app, baseUrl, connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using (app)
                await app.StopAsync();
        }
        finally
        {
            await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database {databaseName} with (force)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}

/// <summary>
/// Elsa 3.7.1's save endpoint checks only <c>write:workflow-definitions</c>, so a request
/// body with <c>publish = true</c> publishes without any publish permission; upstream
/// added the extra check only after 3.8.0-rc2. The platform therefore rejects
/// save-with-publish itself for callers without <c>publish:workflow-definitions</c>:
/// from Elsa Studio, publishing is impossible (ADR-0026).
/// </summary>
internal sealed class BlockSaveWithPublish(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Method == HttpMethods.Post && context.Request.Path == "/elsa/api/workflow-definitions"
            && !context.User.HasClaim("permissions", ElsaPermissions.PublishDefinitions)
            && await PublishesTheDraftAsync(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("publish=true requires publish:workflow-definitions");
            return;
        }

        await next(context);
    }

    private static async Task<bool> PublishesTheDraftAsync(HttpContext context)
    {
        context.Request.EnableBuffering();
        try
        {
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Seek(0L, SeekOrigin.Begin);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("publish", out var publish)
                && publish.ValueKind == JsonValueKind.True;
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            context.Request.Body.Seek(0L, SeekOrigin.Begin);
            return false; // not JSON here; the API rejects the request itself
        }
    }
}
