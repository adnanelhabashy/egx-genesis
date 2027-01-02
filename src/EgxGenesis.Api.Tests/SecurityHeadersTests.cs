using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Tests;

/// <summary>Issue #185: CSP and the standard browser headers on every API response, including
/// 401 and 404. HSTS only when the request is HTTPS. The report route stores no payload.</summary>
public class SecurityHeadersTests
{
    private const string Policy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; " +
        "object-src 'none'; report-uri /api/csp-report";

    [Fact]
    public async Task Every_route_has_the_headers()
    {
        Assert.Equal(Policy, SecurityHeaders.ContentSecurityPolicy);
        Assert.Contains("style-src 'self' 'unsafe-inline'", SecurityHeaders.ContentSecurityPolicy);
        Assert.DoesNotContain("unsafe-eval", SecurityHeaders.ContentSecurityPolicy);
        Assert.Contains("script-src 'self';", SecurityHeaders.ContentSecurityPolicy);
        Assert.Contains("frame-ancestors 'none'", SecurityHeaders.ContentSecurityPolicy);
        Assert.Contains("report-uri /api/csp-report", SecurityHeaders.ContentSecurityPolicy);
        Assert.Contains("frame-src 'self' https://*.egx.test:*",
            SecurityHeaders.ContentSecurityPolicyFor(null, "egx.test"));

        using var factory = new WebApplicationFactory<Program>();
        var policy = ExpectedPolicy(factory);
        // The sign-out form's redirect to Keycloak must pass form-action (ADR-0025).
        var authority = factory.Services.GetRequiredService<IConfiguration>()["Auth:Authority"]!;
        Assert.Contains(
            $"form-action 'self' {new Uri(authority).GetLeftPart(UriPartial.Authority)};", policy);

        using var client = factory.CreateClient();
        client.BaseAddress = new Uri("https://localhost");
        client.DefaultRequestHeaders.Host = "dev.localhost";

        foreach (var path in new[] { "/healthz", "/route-that-does-not-exist" })
        {
            using var response = await client.GetAsync(path);
            AssertHeaders(response, https: true, policy);
        }

        using var denied = await client.GetAsync("/api/design/applications/hr/draft");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        AssertHeaders(denied, https: true, policy);
    }

    [Fact]
    public async Task Plain_http_omits_hsts()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "dev.localhost";

        using var response = await client.GetAsync("/healthz");

        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        Assert.Equal(ExpectedPolicy(factory), Header(response, "Content-Security-Policy"));
    }

    [Fact]
    public async Task Csp_report_logs_no_payload()
    {
        var logs = new List<string>();
        using var factory = LoggedHost(logs);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "dev.localhost";
        client.DefaultRequestHeaders.Add("Origin", "http://dev.localhost");

        const string shellToken = "SYNTHETIC-SHELL-TOKEN-71";
        const string apiToken = "SYNTHETIC-API-TOKEN-72";
        var report = $$$"""
            {"csp-report":{"document-uri":"https://dev.localhost/sign/{{{shellToken}}}?token=super-secret-token","blocked-uri":"https://dev.localhost/api/sign/{{{apiToken}}}/verify","violated-directive":"script-src-elem","effective-directive":"script-src-elem","script-sample":"alert(1) super-secret-token"}}
            """;
        using var content = new StringContent(report, Encoding.UTF8, "application/csp-report");
        using var response = await client.PostAsync("/api/csp-report", content);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var written = string.Join("\n", logs);
        Assert.Contains("script-src-elem", written);
        Assert.Contains("https://dev.localhost/sign/[redacted]", written);
        Assert.Contains("https://dev.localhost/api/sign/[redacted]/verify", written);
        Assert.DoesNotContain(shellToken, written);
        Assert.DoesNotContain(apiToken, written);
        Assert.DoesNotContain("super-secret-token", written);
        Assert.DoesNotContain("alert(1)", written);

        // T23: enrollment handoff credentials and token segments anywhere in the URI are
        // redacted, while the non-credential session path stays readable.
        const string handoffShell = "SYNTHETIC-HANDOFF-SHELL-73";
        const string handoffApi = "SYNTHETIC-HANDOFF-API-74";
        const string nestedToken = "SYNTHETIC-NESTED-TOKEN-75";
        var second = $$$"""
            {"csp-report":{"document-uri":"https://dev.localhost/prefix/sign/enroll/{{{handoffShell}}}?x=1","blocked-uri":"https://dev.localhost/static/api/sign/enroll/{{{handoffApi}}}/confirm","violated-directive":"img-src","effective-directive":"img-src"}}
            """;
        using (var content2 = new StringContent(second, Encoding.UTF8, "application/csp-report"))
        using (var response2 = await client.PostAsync("/api/csp-report", content2))
            Assert.Equal(HttpStatusCode.NoContent, response2.StatusCode);
        var third = $$$"""
            {"csp-report":{"document-uri":"https://dev.localhost/x/sign/{{{nestedToken}}}/extra","blocked-uri":"https://dev.localhost/sign/session/pages/1","violated-directive":"img-src","effective-directive":"img-src"}}
            """;
        using (var content3 = new StringContent(third, Encoding.UTF8, "application/csp-report"))
        using (var response3 = await client.PostAsync("/api/csp-report", content3))
            Assert.Equal(HttpStatusCode.NoContent, response3.StatusCode);
        written = string.Join("\n", logs);
        Assert.Contains("https://dev.localhost/prefix/sign/enroll/[redacted]", written);
        Assert.Contains("https://dev.localhost/static/api/sign/enroll/[redacted]/confirm", written);
        Assert.Contains("https://dev.localhost/x/sign/[redacted]/extra", written);
        Assert.Contains("https://dev.localhost/sign/session/pages/1", written);
        Assert.DoesNotContain(handoffShell, written);
        Assert.DoesNotContain(handoffApi, written);
        Assert.DoesNotContain(nestedToken, written);
        // The shield policy must keep allowing the data: preview path and never require blob:.
        Assert.Contains("img-src 'self' data:", SecurityHeaders.ContentSecurityPolicy);
        Assert.DoesNotContain("blob:", SecurityHeaders.ContentSecurityPolicy);

        using var https = factory.CreateClient();
        https.BaseAddress = new Uri("https://localhost");
        https.DefaultRequestHeaders.Host = "dev.localhost";
        https.DefaultRequestHeaders.Add("Origin", "https://dev.localhost");
        using var other = await https.PostAsync("/api/runtime/probe", content: null);
        var otherBody = await other.Content.ReadAsStringAsync();
        Assert.True(other.StatusCode == HttpStatusCode.BadRequest, otherBody);
        Assert.Contains("csrf_required", otherBody);
    }

    [Theory]
    [InlineData("/admin/email-designer", true)]
    [InlineData("/admin/audit", true)]
    [InlineData("/admin/email-designer/", false)]
    [InlineData("/api/admin/email-designer", false)]
    [InlineData("/tasks", true)]
    [InlineData("/admin/applications/7d1e2f3a-4b5c-6d7e-8f90-a1b2c3d4e5f6/entities/Disclosure/storage-switch", true)]
    public void Runtime_shell_routes_include_the_email_designer(string path, bool expected) =>
        Assert.Equal(expected, RuntimeShellRoutes.IsShellRoute(path));

    [Fact]
    public async Task Api_request_logs_never_contain_sign_or_enrollment_credentials()
    {
        var logs = new List<string>();
        using var factory = LoggedHost(logs);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "dev.localhost";

        const string token = "SYNTHETIC-API-REQUEST-TOKEN-24";
        const string handoff = "SYNTHETIC-API-HANDOFF-CODE-24";
        using (await client.GetAsync($"/sign/{token}")) { }
        using (await client.GetAsync($"/sign/enroll/{handoff}")) { }
        using (await client.GetAsync($"/api/sign/{token}/verify")) { }

        var written = string.Join("\n", logs);
        Assert.DoesNotContain(token, written);
        Assert.DoesNotContain(handoff, written);
        Assert.Contains("HTTP GET /sign/[redacted] started", written);
        Assert.Contains("HTTP GET /sign/enroll/[redacted] started", written);
        Assert.Contains("HTTP GET /api/sign/[redacted]/verify started", written);
    }

    [Fact]
    public async Task Csp_report_rejects_an_oversized_body()
    {
        var logs = new List<string>();
        using var factory = LoggedHost(logs);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Host = "dev.localhost";

        var body = "BODY-SECRET" + new string('x', CspReportEndpoints.MaxReportBytes);
        using var content = new StringContent(body, Encoding.UTF8, "application/csp-report");
        using var response = await client.PostAsync("/api/csp-report", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.DoesNotContain("BODY-SECRET", string.Join("\n", logs));
        Assert.Equal(ExpectedPolicy(factory), Header(response, "Content-Security-Policy"));
    }

    private static WebApplicationFactory<Program> LoggedHost(List<string> logs) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(new ListLoggerProvider(logs))));

    private static string ExpectedPolicy(WebApplicationFactory<Program> factory) =>
        SecurityHeaders.ContentSecurityPolicyFor(
            factory.Services.GetRequiredService<IConfiguration>()["Auth:Authority"],
            factory.Services.GetRequiredService<IConfiguration>()["Platform:Domain"]);

    private static void AssertHeaders(HttpResponseMessage response, bool https, string policy)
    {
        Assert.Equal(policy, Header(response, "Content-Security-Policy"));
        Assert.Equal("max-age=31536000; includeSubDomains", Header(response, "Strict-Transport-Security"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal("same-origin", Header(response, "Cross-Origin-Opener-Policy"));
        Assert.Equal("camera=(), microphone=(), geolocation=(), payment=(), usb=()",
            Header(response, "Permissions-Policy"));
        Assert.True(https);
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.Single()
        : response.Content.Headers.TryGetValues(name, out var content) ? content.Single()
        : throw new Xunit.Sdk.XunitException($"missing header {name}");

    private sealed class ListLoggerProvider(List<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(messages);
        public void Dispose() { }

        private sealed class ListLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                messages.Add(formatter(state, exception));
        }
    }
}
