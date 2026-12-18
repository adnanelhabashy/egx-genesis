using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>Issue #402: an Application's API docs page opens with the BFF session, filters by
/// invoke grants, themes with Genesis tokens, and calls Runtime only with a bearer token.</summary>
[Collection("Postgres")]
public sealed class ApiDocsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = BffLoginFixture.PlatformOrigin;

    [Fact]
    public async Task Docs_open_with_session_filtered_to_grants()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: "get-order");
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);

            using var page = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/docs"));
            var html = await page.Content.ReadAsStringAsync();
            Assert.True(page.StatusCode == HttpStatusCode.OK, html);
            Assert.Contains("<title>Disclosure API v1</title>", html);

            using var doc = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/openapi.json"));
            var raw = await doc.Content.ReadAsStringAsync();
            Assert.True(doc.StatusCode == HttpStatusCode.OK, raw);
            Assert.Contains("get-order", raw);
            Assert.DoesNotContain(seed.OtherEndpointOperationId, raw);
            using var parsed = JsonDocument.Parse(raw);
            Assert.Equal("Disclosure API v1", parsed.RootElement.GetProperty("info").GetProperty("title").GetString());
            var parameter = parsed.RootElement.GetProperty("paths").GetProperty("/orders/{id}")
                .GetProperty("get").GetProperty("parameters")[0];
            Assert.Equal("id", parameter.GetProperty("name").GetString());
            Assert.Equal("path", parameter.GetProperty("in").GetString());
            Assert.True(parameter.GetProperty("required").GetBoolean());
            Assert.Equal("/api/runtime/" + seed.Slug + "/v1",
                parsed.RootElement.GetProperty("servers")[0].GetProperty("url").GetString());
        }
        finally
        {
            await CleanupOriginAsync(seed.AppOrigin);
        }
    }

    [Fact]
    public async Task Cookie_cannot_invoke_runtime_endpoint()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: "get-order");
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);
            using var response = await browser.PostAsJsonAsync(
                new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/orders"),
                new { amount = 100 });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            await CleanupOriginAsync(seed.AppOrigin);
        }
    }

    [Fact]
    public async Task Docs_are_per_application()
    {
        var hr = await SeedPublishedAppWithTwoEndpointsAsync(
            grantInvokeOn: "hr-get-order", keyPrefix: "hr-", name: "HR Docs");
        var fin = await SeedPublishedAppWithTwoEndpointsAsync(
            grantInvokeOn: "fin-get-order", keyPrefix: "fin-", name: "Finance Docs");
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", hr.AppOrigin);
            using var page = await browser.GetAsync(new Uri(hr.AppOrigin, $"/api/runtime/{hr.Slug}/v1/docs"));
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains("<title>HR Docs API v1</title>", html);
            Assert.DoesNotContain("Finance Docs", html);
            Assert.DoesNotContain("fin-", html);

            using var doc = await browser.GetAsync(new Uri(hr.AppOrigin, $"/api/runtime/{hr.Slug}/v1/openapi.json"));
            var raw = await doc.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, doc.StatusCode);
            Assert.Contains("hr-get-order", raw);
            Assert.DoesNotContain("fin-get-order", raw);
            Assert.DoesNotContain("fin-list-orders", raw);

            // The other Application's own page still works for the same person (member of both).
            using var finBrowser = await LoginAtAsync("amira.hassan", "amira-dev-only", fin.AppOrigin);
            using var other = await finBrowser.GetAsync(new Uri(fin.AppOrigin, $"/api/runtime/{fin.Slug}/v1/openapi.json"));
            var otherRaw = await other.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.Contains("fin-get-order", otherRaw);
            Assert.DoesNotContain("hr-get-order", otherRaw);
        }
        finally
        {
            await CleanupOriginAsync(hr.AppOrigin);
            await CleanupOriginAsync(fin.AppOrigin);
        }
    }

    [Fact]
    public async Task No_grant_docs_403()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: null, grantRole: false);
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);
            using var docs = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/docs"));
            Assert.Equal(HttpStatusCode.Forbidden, docs.StatusCode);
            using var openapi = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/openapi.json"));
            Assert.Equal(HttpStatusCode.Forbidden, openapi.StatusCode);

            // Unknown Application and wrong major stay 404.
            using var unknown = await browser.GetAsync(new Uri(seed.AppOrigin, "/api/runtime/no-such-app/v1/docs"));
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var wrongMajor = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v2/docs"));
            Assert.Equal(HttpStatusCode.NotFound, wrongMajor.StatusCode);
        }
        finally
        {
            await CleanupOriginAsync(seed.AppOrigin);
        }
    }

    [Fact]
    public async Task Runtime_context_reports_can_invoke()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: "get-order", grantRole: false);
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);
            using (var before = await browser.GetAsync(new Uri(seed.AppOrigin, "/api/runtime/context")))
            {
                var body = JsonDocument.Parse(await before.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal(HttpStatusCode.OK, before.StatusCode);
                Assert.False(body.GetProperty("canInvoke").GetBoolean());
                Assert.Equal(1, body.GetProperty("apiMajor").GetInt32());
            }

            var access = fixture.Factory.Services.GetRequiredService<IAccess>();
            await access.GrantMembershipAsync(seed.ApplicationId, seed.UserId, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(seed.ApplicationId, "caller", seed.UserId);

            using (var after = await browser.GetAsync(new Uri(seed.AppOrigin, "/api/runtime/context")))
            {
                var body = JsonDocument.Parse(await after.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal(HttpStatusCode.OK, after.StatusCode);
                Assert.True(body.GetProperty("canInvoke").GetBoolean());
            }
        }
        finally
        {
            await CleanupOriginAsync(seed.AppOrigin);
        }
    }

    [Fact]
    public async Task Docs_page_has_strict_csp()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: "get-order");
        var userId = await fixture.Realm.GetUserIdAsync("amira.hassan");
        try
        {
            using var browser = await LoginAtAsync("amira.hassan", "amira-dev-only", seed.AppOrigin);
            var csrf = await BffLoginFixture.CsrfTokenAsync(browser, seed.AppOrigin);
            using var saved = new HttpRequestMessage(HttpMethod.Put,
                new Uri(seed.AppOrigin, "/bff/preferences"))
            {
                Content = JsonContent.Create(new { language = "ar" }),
            };
            saved.Headers.Add("X-CSRF-Token", csrf);
            using (var preferred = await browser.SendAsync(saved))
                Assert.Equal(HttpStatusCode.NoContent, preferred.StatusCode);

            using var page = await browser.GetAsync(new Uri(seed.AppOrigin, $"/api/runtime/{seed.Slug}/v1/docs"));
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);

            var csp = page.Headers.GetValues("Content-Security-Policy").Single();
            Assert.DoesNotContain("unsafe-inline", csp);
            Assert.DoesNotContain("unsafe-eval", csp);
            Assert.Contains("script-src 'self'", csp);
            Assert.Contains("style-src 'self'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);

            Assert.Contains("<html lang=\"ar\" dir=\"rtl\">", html);
            Assert.Contains("/swagger-ui/genesis-docs.css", html);
            Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("style=", html, StringComparison.OrdinalIgnoreCase);

            using var css = await browser.GetAsync(new Uri(seed.AppOrigin, "/swagger-ui/genesis-docs.css"));
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            var content = await css.Content.ReadAsStringAsync();
            Assert.Contains("prefers-color-scheme: dark", content);
            Assert.Contains("--primary", content);
        }
        finally
        {
            await CleanupOriginAsync(seed.AppOrigin);
            await DeletePreferenceAsync(userId);
        }
    }

    [Fact]
    [Trait("Suite", "All")]
    public async Task Docs_try_it_with_personal_token()
    {
        var seed = await SeedPublishedAppWithTwoEndpointsAsync(grantInvokeOn: "list-orders");
        await SeedOrderAsync(seed.ApplicationId, Guid.NewGuid());
        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();
        var created = await tokens.CreateAsync(seed.ApplicationId, seed.UserId, "docs-browser",
            ["endpoints:invoke"], TimeSpan.FromDays(7), ApplicationRolesHash.Compute([], []));
        await using var proxy = await DocsProxy.StartAsync(fixture.Factory.Server.CreateHandler());
        var origin = new Uri($"https://{seed.Slug}.{BffLoginFixture.PlatformDomain}:{proxy.Port}");
        await fixture.Realm.AllowOriginAsync(origin);
        try
        {
            var summary = await RunDocsBrowserAsync(new
            {
                origin = origin.GetLeftPart(UriPartial.Authority),
                slug = seed.Slug,
                username = "amira.hassan",
                password = "amira-dev-only",
                token = created.Token,
            }, async () =>
            {
                Assert.True(await tokens.RevokeAsync(seed.ApplicationId, seed.UserId,
                    canAdminister: false, created.Id));
            });
            using var doc = JsonDocument.Parse(summary);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(200, doc.RootElement.GetProperty("first").GetInt32());
            Assert.Equal(401, doc.RootElement.GetProperty("second").GetInt32());
        }
        finally
        {
            await CleanupOriginAsync(origin);
            await tokens.RevokeAsync(seed.ApplicationId, seed.UserId, canAdminister: false, created.Id);
        }
    }

    private async Task<HttpClient> LoginAtAsync(string username, string password, Uri origin)
    {
        await fixture.Realm.AllowOriginAsync(origin);
        var browser = fixture.CreateBrowser();
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} at {origin} did not complete.");
        return browser;
    }

    private async Task CleanupOriginAsync(Uri origin)
    {
        await fixture.Realm.RemoveRedirectUrisAsync(new Uri(origin, "/signin-oidc").ToString());
    }

    private static async Task DeletePreferenceAsync(Guid userId)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(
            "DELETE FROM access.user_preferences WHERE user_id = $1", conn);
        command.Parameters.AddWithValue(userId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SeededDocsApp> SeedPublishedAppWithTwoEndpointsAsync(
        string? grantInvokeOn = "get-order",
        string keyPrefix = "",
        string name = "Disclosure",
        bool grantRole = true,
        Guid? userId = null)
    {
        using var admin = fixture.CreateBrowser();
        var adminLogin = await KeycloakBrowser.TryLoginAsync(
            admin, new Uri(PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        Assert.True(adminLogin.LoggedIn, "Admin login did not complete.");

        var slug = "d" + Guid.NewGuid().ToString("N")[..12];
        using (var created = await SendDesignAsync(admin, HttpMethod.Post, "/api/admin/applications",
            new { slug, name }))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var application = await fixture.Factory.Services.GetRequiredService<IApplications>()
            .FindBySlugAsync(slug);
        Assert.NotNull(application);
        var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
        var actorId = userId ?? await fixture.Realm.GetUserIdAsync("amira.hassan");
        var firstKey = $"{keyPrefix}get-order";
        var otherKey = $"{keyPrefix}list-orders";

        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        await apps.SaveDraftAsync(application.Id, adminId, DefinitionKind.DataModel, "orders",
            """{"fields":[{"name":"amount","type":"number"}]}""", 0);
        await apps.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint, firstKey,
            $$"""{"method":"GET","path":"orders/{id:guid}","mode":"records","target":{"entity":"orders","operation":"get"},"async":false}""",
            0);
        await apps.SaveDraftAsync(application.Id, adminId, DefinitionKind.Endpoint, otherKey,
            """{"method":"GET","path":"orders","mode":"records","target":{"entity":"orders","operation":"list"},"async":false}""",
            0);
        var permissions = new List<object>();
        if (grantInvokeOn is not null)
            permissions.Add(new { action = "invoke", entity = grantInvokeOn });
        permissions.Add(new { action = "read", entity = "orders" });
        await apps.SaveDraftAsync(application.Id, adminId, DefinitionKind.RolePermissions, "caller",
            JsonSerializer.Serialize(new { permissions }), 0);

        using (var published = await SendDesignAsync(admin, HttpMethod.Post,
                   $"/api/design/applications/{slug}/publish", new { }))
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        if (grantRole)
        {
            var access = fixture.Factory.Services.GetRequiredService<IAccess>();
            await access.GrantMembershipAsync(application.Id, actorId, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(application.Id, "caller", actorId);
        }

        return new SeededDocsApp(
            slug, name, application.Id, new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}"),
            actorId, firstKey, otherKey);
    }

    private static async Task<HttpResponseMessage> SendDesignAsync(HttpClient browser, HttpMethod method,
        string path, object? body)
    {
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser, PlatformOrigin);
        using var request = new HttpRequestMessage(method, new Uri(PlatformOrigin, path))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        return await browser.SendAsync(request);
    }

    private static async Task SeedOrderAsync(Guid applicationId, Guid orderId)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, data_model_version, revision)
            VALUES ($1, $2, 'orders', '{"amount":100}'::jsonb, 1, 1)
            """, conn);
        command.Parameters.AddWithValue(orderId);
        command.Parameters.AddWithValue(applicationId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> RunDocsBrowserAsync(object config, Func<Task> onReady)
    {
        var repoRoot = FindRepoRoot();
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(repoRoot, "web", "tests", "api-docs.mjs"));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start node.");
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(config));
            await process.StandardInput.FlushAsync();
            string? ready = null;
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("READY", StringComparison.Ordinal))
                {
                    ready = line;
                    break;
                }
            }
            if (ready is null)
                throw new InvalidOperationException($"Browser script ended before READY.\n{await stderr}");
            await onReady();
            await process.StandardInput.WriteLineAsync("REVOKE");
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            var rest = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var errors = await stderr;
            Assert.True(process.ExitCode == 0, $"Browser script failed:\n{rest}\n{errors}");
            return rest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(line => line.StartsWith('{'))
                ?? throw new InvalidOperationException($"Browser script printed no summary: {rest}");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Browser script did not finish in time.\n{await stderr}");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "build.sh")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private sealed class DocsProxy : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly HttpMessageInvoker server;
        private readonly X509Certificate2 certificate;

        private DocsProxy(WebApplication app, HttpMessageInvoker server, X509Certificate2 certificate, int port)
        {
            this.app = app;
            this.server = server;
            this.certificate = certificate;
            Port = port;
        }

        public int Port { get; }

        public static async Task<DocsProxy> StartAsync(HttpMessageHandler handler)
        {
            var certificate = CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0,
                listen => listen.UseHttps(certificate)));
            var app = builder.Build();
            var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            app.Run(async context =>
            {
                byte[] body;
                using (var buffer = new MemoryStream())
                {
                    await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
                    body = buffer.ToArray();
                }
                var target = new Uri($"https://{context.Request.Host}{context.Request.Path}{context.Request.QueryString}");
                using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target)
                {
                    Content = body.Length > 0 ? new ByteArrayContent(body) : null,
                };
                request.Headers.Host = context.Request.Host.Value;
                foreach (var header in context.Request.Headers)
                {
                    if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                        || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                        request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
                using var response = await invoker.SendAsync(request, context.RequestAborted);
                context.Response.StatusCode = (int)response.StatusCode;
                foreach (var header in response.Headers)
                {
                    if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                }
                foreach (var header in response.Content.Headers)
                {
                    if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                        && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                }
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            return new DocsProxy(app, invoker, certificate, new Uri(address).Port);
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
            server.Dispose();
            certificate.Dispose();
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=egx-docs-test", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null);
        }
    }

    private sealed record SeededDocsApp(
        string Slug,
        string Name,
        Guid ApplicationId,
        Uri AppOrigin,
        Guid UserId,
        string FirstOperationId,
        string OtherEndpointOperationId);
}
