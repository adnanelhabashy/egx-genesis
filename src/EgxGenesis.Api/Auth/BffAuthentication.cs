using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// Adapts the Access module's session store (ADR-0001 seam: a plain byte store) to ASP.NET Core's
/// <see cref="ITicketStore"/>. The ticket — which carries the OIDC tokens — is serialized and
/// protected with Data Protection before it is stored, so the database never sees usable tokens
/// and the browser never sees them at all (ADR-0025).
/// </summary>
internal sealed class BffTicketStore(IBffSessionStore sessions, IDataProtectionProvider dataProtection)
    : ITicketStore
{
    private readonly TicketDataFormat format =
        new(dataProtection.CreateProtector("EgxGenesis.Bff.AuthTickets"));

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        // Unlinkable, unguessable key; the cookie only ever carries this.
        var key = AccessSessionRegistration.NewSessionKey();
        await sessions.StoreAsync(key, Serialize(ticket), Expiry(ticket));
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) =>
        sessions.RenewAsync(key, Serialize(ticket), Expiry(ticket));

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var session = await sessions.RetrieveAsync(key);
        if (session is null)
            return null;
        try
        {
            return format.Unprotect(Encoding.UTF8.GetString(session.Ticket));
        }
        catch (CryptographicException)
        {
            // Tampered with or protected under a discarded key: treat as no session.
            return null;
        }
    }

    public Task RemoveAsync(string key) => sessions.RemoveAsync(key);

    private byte[] Serialize(AuthenticationTicket ticket) =>
        Encoding.UTF8.GetBytes(format.Protect(ticket));

    private static DateTimeOffset Expiry(AuthenticationTicket ticket) =>
        ticket.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow.AddHours(8);
}

/// <summary>Cookie and OIDC wiring for the BFF (ADR-0025), all from the box — no Duende.BFF (ADR-0050).</summary>
public static class BffAuthentication
{
    public const string OidcScheme = "oidc";

    public static IServiceCollection AddBffAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddBffSessionStore(configuration["Access:ConnectionString"]
            ?? throw new InvalidOperationException("Access:ConnectionString is required (BFF session store)."));

        services.AddSingleton<BffTicketStore>();

        // CSRF for cookie-authenticated APIs (RFC 10017): a JS-readable token cookie echoed
        // back in a header, plus an Origin check — SameSite alone is not enough when sites
        // share an eTLD+1 (ADR-0020 subdomains).
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "__Host-egxg.csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.HttpOnly = false; // the SPA reads it and echoes it in the header
            options.Cookie.IsEssential = true;
            options.HeaderName = "X-CSRF-Token";
        });

        services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OidcScheme; // a challenge sends the browser to Keycloak
            options.DefaultSignOutScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(options =>
        {
            // RFC 10017 / ADR-0020: host-only (no Domain attribute, hence the __Host- prefix),
            // HTTP-only, Secure, and SameSite=Lax — Lax, not Strict, so the first top-level
            // navigation from the platform-domain Task Inbox to {slug}.<platform> still carries
            // the cookie instead of triggering an extra login redirect. Cross-site writes are
            // blocked by the CSRF checks.
            options.Cookie.Name = "__Host-egxg.session";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = true;

            // The BFF's protected APIs answer 401 themselves; no HTML redirects to a login page.
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        })
        .AddOpenIdConnect(OidcScheme, options =>
        {
            options.Authority = configuration["Auth:Authority"];
            options.ClientId = configuration["Auth:ClientId"];
            options.ClientSecret = configuration["Auth:ClientSecret"];
            options.RequireHttpsMetadata = bool.Parse(configuration["Auth:RequireHttpsMetadata"] ?? "true");

            options.ResponseType = "code";
            options.UsePkce = true;
            options.MapInboundClaims = false; // keep Keycloak's claim names (sub, name, department…)
            options.SaveTokens = true; // tokens live in the server-side ticket, never the browser
            options.TokenValidationParameters.NameClaimType = "name";
        });

        // The cookie handler keeps only the opaque key in the browser; the ticket itself sits in
        // the Access module's store (ITicketStore), so sessions are revocable server-side.
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .PostConfigure<IServiceProvider>(
                (options, sp) => options.SessionStore = sp.GetRequiredService<BffTicketStore>());

        return services;
    }
}
