using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Npgsql;
using Swashbuckle.AspNetCore.SwaggerUI;

namespace EgxGenesis.Api.Tests.Spikes;

/// <summary>
/// P8 spike harness (issue #49). One PostgreSQL schema holds everything the dispatcher
/// needs — immutable Releases with their route tables, the idempotency records, the
/// Personal API Token status cache (ADR-0031) and the stub dispatch log. Two or more
/// <see cref="DynamicApiHost"/> instances are the "two hosts" of ADR-0042/0045: each
/// keeps its own in-memory snapshot and learns about a new Release only through the
/// internal refresh Endpoint (ADR-0045) or its own re-check.
/// </summary>
public sealed class DynamicApiSpike : IAsyncLifetime
{
    private NpgsqlDataSource? dataSource;

    internal NpgsqlDataSource DataSource => dataSource ?? throw new InvalidOperationException("Not initialized.");

    public async Task InitializeAsync()
    {
        dataSource = NpgsqlDataSource.Create(PostgresTestSettings.AdminConnectionString);
        await ExecuteAsync("""
            DROP SCHEMA IF EXISTS app_p8 CASCADE;
            CREATE SCHEMA app_p8;
            CREATE TABLE app_p8.release (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                app_slug text NOT NULL,
                major int NOT NULL,
                routes jsonb NOT NULL,
                openapi jsonb NOT NULL,
                published_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE app_p8.endpoint_idempotency (
                app_slug text NOT NULL,
                endpoint_key text NOT NULL,
                major int NOT NULL,
                caller_token_hash text NOT NULL,
                idempotency_key text NOT NULL,
                fingerprint text NOT NULL,
                response_status int NOT NULL,
                response_body jsonb NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (app_slug, endpoint_key, major, caller_token_hash, idempotency_key)
            );
            CREATE TABLE app_p8.api_token (
                token_hash text PRIMARY KEY,
                username text NOT NULL,
                enabled boolean NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE app_p8.call_log (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                host_name text NOT NULL,
                app_slug text NOT NULL,
                endpoint_key text NOT NULL,
                payload jsonb,
                correlation_id text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now()
            );
            """);
    }

    public async Task DisposeAsync()
    {
        if (dataSource is not null)
        {
            await ExecuteAsync("DROP SCHEMA IF EXISTS app_p8 CASCADE;");
            await dataSource.DisposeAsync();
        }
    }

    public async Task<DynamicApiHost> StartHostAsync(string name, DynamicApiHostOptions options)
    {
        return await DynamicApiHost.StartAsync(DataSource, name, options);
    }

    /// <summary>Publish a new immutable Release: generate its OpenAPI 3.1 document once and store both (ADR-0008).</summary>
    public async Task PublishAsync(string appSlug, int major, RouteDef[] routes)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(routes.Select(r => new RouteDef(r.Method, r.Path, r.EndpointKey)));
        var openapi = SerializeAsV31(BuildOpenApiDocument(appSlug, major, routes));
        await using var cmd = DataSource.CreateCommand("""
            INSERT INTO app_p8.release (app_slug, major, routes, openapi)
            VALUES ($1, $2, $3::jsonb, $4::jsonb)
            """);
        cmd.Parameters.AddWithValue(appSlug);
        cmd.Parameters.AddWithValue(major);
        cmd.Parameters.AddWithValue(json);
        cmd.Parameters.AddWithValue(openapi);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string SerializeAsV31(OpenApiDocument document)
    {
        using var writer = new StringWriter();
        document.SerializeAsV31(new OpenApiJsonWriter(writer));
        writer.Flush();
        return writer.ToString();
    }

    private static OpenApiDocument BuildOpenApiDocument(string appSlug, int major, RouteDef[] routes)
    {
        var document = new OpenApiDocument
        {
            Info = new OpenApiInfo { Title = $"EGX Genesis runtime — {appSlug}", Version = $"{major}.0.0" },
        };
        foreach (var route in routes)
        {
            var pathItem = new OpenApiPathItem();
            pathItem.AddOperation(ToHttpMethod(route.Method), new OpenApiOperation
            {
                OperationId = route.EndpointKey,
                Responses = new OpenApiResponses { ["200"] = new OpenApiResponse { Description = "OK" } },
            });
            document.Paths.Add($"/api/runtime/{appSlug}/v{major}{route.Path}", pathItem);
        }

        return document;
    }

    private static System.Net.Http.HttpMethod ToHttpMethod(string method) => method switch
    {
        "GET" => System.Net.Http.HttpMethod.Get,
        "POST" => System.Net.Http.HttpMethod.Post,
        "PUT" => System.Net.Http.HttpMethod.Put,
        "PATCH" => System.Net.Http.HttpMethod.Patch,
        "DELETE" => System.Net.Http.HttpMethod.Delete,
        _ => throw new ArgumentException($"Unsupported method {method}", nameof(method)),
    };

    /// <summary>The Publish final step of ADR-0045: every host confirms its refresh.</summary>
    public async Task RefreshHostAsync(DynamicApiHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, host.BaseUrl + "/internal/refresh-release");
        request.Headers.Add("X-Service-Identity", DynamicApiHost.ServiceIdentityToken);
        using var response = await host.Client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(15));
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Issue a Personal API Token (ADR-0031): random opaque value, only its SHA-256 hash is stored.</summary>
    public async Task<ApiToken> CreateTokenAsync(string username)
    {
        var raw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        await using var cmd = DataSource.CreateCommand("INSERT INTO app_p8.api_token (token_hash, username, enabled) VALUES ($1, $2, true)");
        cmd.Parameters.AddWithValue(ApiToken.Hash(raw));
        cmd.Parameters.AddWithValue(username);
        await cmd.ExecuteNonQueryAsync();
        return new ApiToken(raw);
    }

    /// <summary>The Keycloak event listener's push (ADR-0031): disabling the person invalidates every token.</summary>
    public async Task DisableUserAsync(string username)
    {
        await using var cmd = DataSource.CreateCommand("UPDATE app_p8.api_token SET enabled = false WHERE username = $1");
        cmd.Parameters.AddWithValue(username);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<long> CountCallsAsync(string appSlug, string endpointKey)
    {
        await using var cmd = DataSource.CreateCommand("SELECT count(*) FROM app_p8.call_log WHERE app_slug = $1 AND endpoint_key = $2");
        cmd.Parameters.AddWithValue(appSlug);
        cmd.Parameters.AddWithValue(endpointKey);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    internal async Task ExecuteAsync(string sql)
    {
        await using var cmd = DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }
}

public sealed record RouteDef(string Method, string Path, string EndpointKey);

/// <summary>An issued Personal API Token; the raw value exists only in the caller's hand (ADR-0031).</summary>
public sealed class ApiToken
{
    internal ApiToken(string raw) => Raw = raw;

    public string Raw { get; }

    public static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    public HttpRequestMessage Authorize(HttpRequestMessage request)
    {
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Raw);
        return request;
    }
}

public sealed record DynamicApiHostOptions(TimeSpan TokenCacheTtl, int RateLimitPermits, TimeSpan RateLimitWindow)
{
    /// <summary>The ADR-0031 worst case: a cached "enabled" verdict may live at most this long.</summary>
    public static readonly TimeSpan ProductionTokenCacheTtl = TimeSpan.FromMinutes(5);

    public static DynamicApiHostOptions Defaults { get; } = new(ProductionTokenCacheTtl, 1000, TimeSpan.FromMinutes(1));

    public static DynamicApiHostOptions FastRevocation { get; } = Defaults with { TokenCacheTtl = TimeSpan.FromSeconds(2) };

    public static DynamicApiHostOptions TightRateLimit { get; } = Defaults with { RateLimitPermits = 5, RateLimitWindow = TimeSpan.FromSeconds(10) };
}

public sealed class DynamicApiHost : IAsyncDisposable
{
    internal const string ServiceIdentityToken = "egx-p8-dev-only"; // Throwaway development credential (ADR-0032 stub).

    private readonly WebApplication app;
    private readonly DispatcherState state;

    private DynamicApiHost(WebApplication app, DispatcherState state)
    {
        this.app = app;
        this.state = state;
        Client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    }

    public string BaseUrl { get; private init; } = "";

    public HttpClient Client { get; }

    internal static async Task<DynamicApiHost> StartAsync(NpgsqlDataSource dataSource, string name, DynamicApiHostOptions options)
    {
        var port = FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        var state = new DispatcherState(dataSource, name, options);
        var host = new DynamicApiHost(app, state) { BaseUrl = $"http://127.0.0.1:{port}" };

        app.UseSwaggerUI(options =>
        {
            options.RoutePrefix = "docs";
            options.SwaggerEndpoint("/openapi/demo/v1.json", "demo v1");
        });

        app.MapPost("/internal/refresh-release", (Func<HttpContext, Task<IResult>>)host.RefreshAsync);
        app.MapGet("/openapi/{appSlug}/v{major:int}.json", (Func<HttpContext, Task<IResult>>)host.ServeOpenApiAsync);
        app.MapMethods(
            "/api/runtime/{appSlug}/v{major:int}/{**path}",
            ["GET", "POST", "PUT", "PATCH", "DELETE"],
            (Func<HttpContext, Task>)host.DispatchAsync);

        await app.StartAsync();
        return host;
    }

    private async Task<IResult> RefreshAsync(HttpContext ctx)
    {
        // Internal-only refresh Endpoint (ADR-0045), authenticated as a Service Identity (ADR-0032).
        if (!string.Equals(ctx.Request.Headers["X-Service-Identity"], ServiceIdentityToken, StringComparison.Ordinal))
            return Problem(ctx, StatusCodes.Status403Forbidden, "Forbidden");
        await state.RefreshAsync();
        return Results.Ok(new { refreshed = true });
    }

    private async Task<IResult> ServeOpenApiAsync(HttpContext ctx)
    {
        var appSlug = Convert.ToString(ctx.Request.RouteValues["appSlug"]) ?? "";
        var major = Convert.ToInt32(ctx.Request.RouteValues["major"]);
        if (!state.Releases.TryGetValue((appSlug, major), out var release))
            return Problem(ctx, StatusCodes.Status404NotFound, "No release for this Application and version");
        return Results.Content(release.OpenapiJson, "application/json");
    }

    private async Task DispatchAsync(HttpContext ctx)
    {
        var appSlug = Convert.ToString(ctx.Request.RouteValues["appSlug"]) ?? "";
        var major = Convert.ToInt32(ctx.Request.RouteValues["major"]);
        var path = (string?)ctx.Request.RouteValues["path"] ?? "";
        var correlationId = ctx.TraceIdentifier;

        if (!state.Releases.TryGetValue((appSlug, major), out var release))
        {
            await WriteProblemAsync(ctx, StatusCodes.Status503ServiceUnavailable, "No active release", correlationId);
            return;
        }

        // shortcut: spike template matcher ({param} segments only); Phase 4 uses TemplateMatcher (research runtime-endpoints §1).
        var route = release.Routes.FirstOrDefault(r =>
            string.Equals(r.Method, ctx.Request.Method, StringComparison.OrdinalIgnoreCase) && TemplateMatches(r.Path, path));
        if (route is null)
        {
            // Identical body whether the path or the caller's Partner scope forbids it (ADR-0022).
            await WriteProblemAsync(ctx, StatusCodes.Status404NotFound, "Not found", correlationId);
            return;
        }

        if (!TryReadBearer(ctx, out var rawToken))
        {
            await WriteProblemAsync(ctx, StatusCodes.Status401Unauthorized, "Missing or malformed bearer token", correlationId);
            return;
        }

        var tokenHash = ApiToken.Hash(rawToken);
        var now = DateTimeOffset.UtcNow;
        if (!state.TokenCache.TryGetValue(tokenHash, out var cached) || now - cached.CheckedAt > state.Options.TokenCacheTtl)
        {
            bool? enabled = await state.ReadTokenEnabledAsync(tokenHash);
            if (enabled is null)
            {
                await WriteProblemAsync(ctx, StatusCodes.Status401Unauthorized, "Invalid token", correlationId);
                return;
            }

            cached = new CachedToken(enabled.Value, now);
            state.TokenCache[tokenHash] = cached;
        }

        if (!cached.Enabled)
        {
            await WriteProblemAsync(ctx, StatusCodes.Status401Unauthorized, "Token revoked", correlationId);
            return;
        }

        // Approximate per-node rate limit (ADR-0042): in-process counters partitioned by token,
        // so each node enforces its share of the Partner quota independently.
        using var lease = state.RateLimiter.AttemptAcquire(tokenHash);
        if (!lease.IsAcquired)
        {
            var retryAfterSeconds = lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter)
                ? (int)Math.Ceiling(retryAfter.TotalSeconds)
                : (int)Math.Ceiling(state.Options.RateLimitWindow.TotalSeconds);
            ctx.Response.Headers.RetryAfter = retryAfterSeconds.ToString();
            await WriteProblemAsync(ctx, StatusCodes.Status429TooManyRequests, "Rate limit exceeded", correlationId);
            return;
        }

        var body = route.Method is "GET" or "DELETE" ? null : await new StreamReader(ctx.Request.Body).ReadToEndAsync();

        if (route.Method is "POST" or "PUT" or "PATCH")
        {
            var key = ctx.Request.Headers["Idempotency-Key"].ToString();
            if (key.Length == 0)
            {
                await WriteProblemAsync(ctx, StatusCodes.Status400BadRequest, "Missing Idempotency-Key", correlationId);
                return;
            }

            string? canonical = null;
            try
            {
                canonical = System.Text.Json.Nodes.JsonNode.Parse(body!)?.ToJsonString();
            }
            catch (System.Text.Json.JsonException)
            {
                // .NET 10 maps malformed JSON to 500 through the exception handler; the dispatcher maps it explicitly (research §6).
                await WriteProblemAsync(ctx, StatusCodes.Status400BadRequest, "Malformed JSON body", correlationId);
                return;
            }

            // shortcut: fingerprint is the SHA-256 of the re-serialized JSON; property-order differences
            // fingerprint differently here, Phase 4 must canonicalize (JCS) before hashing.
            var fingerprint = ApiToken.Hash(canonical ?? "");
            var result = await state.DispatchIdempotentAsync(
                release, route, tokenHash, key, fingerprint, correlationId, ctx.Request.Path.Value ?? "",
                (conn, tx) => DispatchStubAsync(ctx, release, route, tokenHash, correlationId, body, conn, tx));
            await WriteJsonAsync(
                ctx,
                result.Status,
                result.Body,
                correlationId,
                result.Status >= 400 ? "application/problem+json" : "application/json");
            return;
        }

        var response = await DispatchStubAsync(ctx, release, route, tokenHash, correlationId, body);
        await WriteJsonAsync(ctx, StatusCodes.Status200OK, response, correlationId);
    }

    private async Task<string> DispatchStubAsync(HttpContext ctx, ReleaseSnapshot release, RouteDef route, string tokenHash, string correlationId, string? body, NpgsqlConnection? connection = null, NpgsqlTransaction? tx = null)
    {
        // The spike dispatches to a stub that logs the call; Phases 1/4 dispatch to Elsa or Records (ADR-0008).
        await using var cmd = connection is null ? state.DataSource.CreateCommand() : connection.CreateCommand();
        if (tx is not null)
            cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO app_p8.call_log (host_name, app_slug, endpoint_key, payload, correlation_id)
            VALUES ($1, $2, $3, $4::jsonb, $5)
            """;
        cmd.Parameters.AddWithValue(state.Name);
        cmd.Parameters.AddWithValue(release.AppSlug);
        cmd.Parameters.AddWithValue(route.EndpointKey);
        cmd.Parameters.AddWithValue(body is null ? DBNull.Value : body);
        cmd.Parameters.AddWithValue(correlationId);
        await cmd.ExecuteNonQueryAsync();
        return $$"""{"ok":true,"host":"{{state.Name}}","endpoint":"{{route.EndpointKey}}"}""";
    }

    private static bool TemplateMatches(string template, string path)
    {
        var t = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (t.Length != p.Length)
            return false;
        for (var i = 0; i < t.Length; i++)
            if (!t[i].StartsWith('{') && !string.Equals(t[i], p[i], StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool TryReadBearer(HttpContext ctx, out string token)
    {
        token = "";
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length < 8)
            return false;
        token = header["Bearer ".Length..].Trim();
        return token.Length > 0;
    }

    private static IResult Problem(HttpContext ctx, int status, string title) =>
        Results.Json(
            new { type = $"urn:egx:problem:{status}", title, status, instance = ctx.Request.Path.Value, correlationId = ctx.TraceIdentifier },
            statusCode: status,
            contentType: "application/problem+json");

    private static async Task WriteProblemAsync(HttpContext ctx, int status, string title, string correlationId)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync(ProblemJson(status, title, ctx.Request.Path.Value ?? "", correlationId));
    }

    internal static string ProblemJson(int status, string title, string instance, string correlationId) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = $"urn:egx:problem:{status}",
            title,
            status,
            instance,
            correlationId,
        });

    private static async Task WriteJsonAsync(HttpContext ctx, int status, string json, string correlationId, string contentType = "application/json")
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers["X-Correlation-Id"] = correlationId;
        await ctx.Response.WriteAsync(json);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
        state.Dispose();
    }
}

/// <summary>Everything a host holds in memory; the refresh Endpoint rebuilds and atomically swaps it (ADR-0045).</summary>
internal sealed class DispatcherState : IDisposable
{
    private volatile IReadOnlyDictionary<(string App, int Major), ReleaseSnapshot> releases =
        new Dictionary<(string, int), ReleaseSnapshot>();

    private readonly ConcurrentDictionary<string, CachedToken> tokenCache = new();
    private readonly System.Threading.RateLimiting.PartitionedRateLimiter<string> rateLimiter;

    public DispatcherState(NpgsqlDataSource dataSource, string name, DynamicApiHostOptions options)
    {
        DataSource = dataSource;
        Name = name;
        Options = options;
        rateLimiter = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.RateLimitPermits,
                Window = options.RateLimitWindow,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
            }));
    }

    public NpgsqlDataSource DataSource { get; }

    public string Name { get; }

    public DynamicApiHostOptions Options { get; }

    public IReadOnlyDictionary<(string App, int Major), ReleaseSnapshot> Releases => releases;

    public ConcurrentDictionary<string, CachedToken> TokenCache => tokenCache;

    public System.Threading.RateLimiting.PartitionedRateLimiter<string> RateLimiter => rateLimiter;

    public async Task RefreshAsync()
    {
        await using var cmd = DataSource.CreateCommand("""
            SELECT DISTINCT ON (app_slug, major) app_slug, major, routes::text, openapi::text
            FROM app_p8.release
            ORDER BY app_slug, major, id DESC
            """);
        var loaded = new Dictionary<(string, int), ReleaseSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var appSlug = reader.GetString(0);
            var major = reader.GetInt32(1);
            var routes = System.Text.Json.JsonSerializer.Deserialize<RouteDef[]>(reader.GetString(2))!;
            loaded[(appSlug, major)] = new ReleaseSnapshot(appSlug, major, routes, reader.GetString(3));
        }

        Interlocked.Exchange(ref releases, loaded);
    }

    public async Task<bool?> ReadTokenEnabledAsync(string tokenHash)
    {
        await using var cmd = DataSource.CreateCommand("SELECT enabled FROM app_p8.api_token WHERE token_hash = $1");
        cmd.Parameters.AddWithValue(tokenHash);
        return (bool?)(await cmd.ExecuteScalarAsync());
    }

    /// <summary>
    /// Claim the idempotency key and dispatch inside one transaction (ADR-0008; research §5):
    /// the record, the stub dispatch write and the stored response commit or roll back together.
    /// </summary>
    public async Task<IdempotencyResult> DispatchIdempotentAsync(
        ReleaseSnapshot release, RouteDef route, string caller, string key, string fingerprint,
        string correlationId, string instance, Func<NpgsqlConnection, NpgsqlTransaction, Task<string>> dispatch)
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        try
        {
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO app_p8.endpoint_idempotency
                        (app_slug, endpoint_key, major, caller_token_hash, idempotency_key, fingerprint, response_status, response_body)
                    VALUES ($1, $2, $3, $4, $5, $6, 0, '{}'::jsonb)
                    ON CONFLICT DO NOTHING
                    RETURNING fingerprint
                    """;
                AddKeyParameters(insert, release, route, caller, key, fingerprint);
                if (await insert.ExecuteScalarAsync() is null)
                {
                    return await ReadExistingAsync(tx, connection, release, route, caller, key, fingerprint, correlationId, instance);
                }
            }

            var body = await dispatch(connection, tx);
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE app_p8.endpoint_idempotency
                    SET response_status = 200, response_body = $7::jsonb
                    WHERE app_slug = $1 AND endpoint_key = $2 AND major = $3 AND caller_token_hash = $4 AND idempotency_key = $5
                    """;
                AddKeyParameters(update, release, route, caller, key, fingerprint);
                update.Parameters.AddWithValue(body);
                await update.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return new IdempotencyResult(200, body);
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    private async Task<IdempotencyResult> ReadExistingAsync(
        NpgsqlTransaction tx, NpgsqlConnection connection, ReleaseSnapshot release, RouteDef route, string caller, string key, string fingerprint,
        string correlationId, string instance)
    {
        await using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = """
            SELECT fingerprint, response_status, response_body::text
            FROM app_p8.endpoint_idempotency
            WHERE app_slug = $1 AND endpoint_key = $2 AND major = $3 AND caller_token_hash = $4 AND idempotency_key = $5
            """;
        AddKeyParameters(read, release, route, caller, key, fingerprint);
        string existingFingerprint;
        int status;
        string storedBody;
        await using (var reader = await read.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            existingFingerprint = reader.GetString(0);
            status = reader.GetInt32(1);
            storedBody = reader.GetString(2);
        }

        await tx.CommitAsync();

        if (existingFingerprint != fingerprint)
            return new IdempotencyResult(422, DynamicApiHost.ProblemJson(422, "Idempotency-Key reused with a different payload", instance, correlationId));
        if (status == 0)
            return new IdempotencyResult(409, DynamicApiHost.ProblemJson(409, "Original request still in progress", instance, correlationId));
        return new IdempotencyResult(status, storedBody);
    }

    private static void AddKeyParameters(NpgsqlCommand cmd, ReleaseSnapshot release, RouteDef route, string caller, string key, string fingerprint)
    {
        cmd.Parameters.AddWithValue(release.AppSlug);
        cmd.Parameters.AddWithValue(route.EndpointKey);
        cmd.Parameters.AddWithValue(release.Major);
        cmd.Parameters.AddWithValue(caller);
        cmd.Parameters.AddWithValue(key);
        cmd.Parameters.AddWithValue(fingerprint);
    }

    public void Dispose() => rateLimiter.Dispose();
}

internal sealed record ReleaseSnapshot(string AppSlug, int Major, RouteDef[] Routes, string OpenapiJson);

internal sealed record IdempotencyResult(int Status, string Body);

internal sealed record CachedToken(bool Enabled, DateTimeOffset CheckedAt);
