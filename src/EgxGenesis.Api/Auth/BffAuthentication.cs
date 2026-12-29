using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Account;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// Adapts the Access module's session store (ADR-0001 seam: a plain byte store) to ASP.NET Core's
/// <see cref="ITicketStore"/>. The ticket — which carries the OIDC tokens — is serialized and
/// protected with Data Protection before it is stored, so the database never sees usable tokens
/// and the browser never sees them at all (ADR-0025).
/// </summary>
internal sealed class BffTicketStore(
    IBffSessionStore sessions, IDataProtectionProvider dataProtection, TimeProvider time,
    IBffSessionStatus status, IHttpContextAccessor httpContextAccessor,
    IConfiguration configuration, ILogger<BffTicketStore> logger) : ITicketStore
{
    private readonly TicketDataFormat format =
        new(dataProtection.CreateProtector("EgxGenesis.Bff.AuthTickets"));
    private readonly TimeSpan externalIdle = TimeSpan.FromMinutes(
        configuration.GetValue("Auth:Session:ExternalIdleMinutes", 30));
    private readonly TimeSpan internalIdle = TimeSpan.FromHours(
        configuration.GetValue("Auth:Session:InternalIdleHours", 8));

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        // Unlinkable, unguessable key; the cookie only ever carries this.
        var key = AccessSessionRegistration.NewSessionKey();
        await sessions.StoreAsync(key, Serialize(ticket), Expiry(ticket),
            ticket.Principal.FindFirst("sub")?.Value ?? "",
            ticket.Principal.FindFirst("sid")?.Value);
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket) =>
        throw new NotSupportedException("Sliding renewal is disabled for BFF sessions.");

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var now = time.GetUtcNow();
        var session = await sessions.GetAsync(key, now);
        if (session is null)
            return null;

        var context = httpContextAccessor.HttpContext;
        var idleLimit = context is not null && ApplicationHost.SlugOf(context) is not null
            ? externalIdle
            : internalIdle;
        if (now - session.LastSeenAt > idleLimit)
        {
            await sessions.RemoveAsync(key);
            return null;
        }

        AuthenticationTicket? ticket;
        try
        {
            ticket = format.Unprotect(Encoding.UTF8.GetString(session.Ticket));
        }
        catch (CryptographicException)
        {
            // Tampered with or protected under a discarded key: treat as no session.
            await sessions.RemoveAsync(key);
            return null;
        }
        if (ticket is null)
            return null;

        if (now - session.CheckedAt >= TimeSpan.FromMinutes(5))
        {
            RefreshedTokens? refreshed = null;
            var refreshToken = ticket.Properties.GetTokenValue("refresh_token");
            if (!string.IsNullOrEmpty(refreshToken))
            {
                try
                {
                    refreshed = await status.RefreshAsync(session.Sub, refreshToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
                {
                    logger.LogWarning(ex, "BFF session refresh failed; ending session.");
                }
            }
            if (refreshed is null)
            {
                await sessions.RemoveAsync(key);
                return null;
            }

            ticket.Properties.UpdateTokenValue("access_token", refreshed.AccessToken);
            ticket.Properties.UpdateTokenValue("refresh_token", refreshed.RefreshToken);
            if (refreshed.IdToken is not null)
                ticket.Properties.UpdateTokenValue("id_token", refreshed.IdToken);
            // Keep the original absolute ExpiresUtc so token rotation cannot extend the session forever.
            await sessions.UpdateTicketAsync(key, Serialize(ticket), now);
        }
        else
        {
            await sessions.TouchAsync(key, now);
        }

        return ticket;
    }

    public Task RemoveAsync(string key) => sessions.RemoveAsync(key);

    private byte[] Serialize(AuthenticationTicket ticket) =>
        Encoding.UTF8.GetBytes(format.Protect(ticket));

    private DateTimeOffset Expiry(AuthenticationTicket ticket) =>
        ticket.Properties.ExpiresUtc ?? time.GetUtcNow().AddHours(8);
}

/// <summary>ADR-0027 amendment (#480): a Partner User's browser session through the internet
/// gateway must carry <c>amr</c> <c>otp</c>/<c>mfa</c> (or the shared <c>acr</c> rule); without
/// it the API treats the session as absent and a login restarts once with <c>prompt=login</c>.</summary>
internal static class GatewayMfa
{
    public const string PromptLoginItem = "EgxGenesis.GatewayMfa.PromptLogin";

    public static async Task<bool> RequiresCodeAsync(HttpContext context, ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (PersonalTokenEndpoints.HasMfa(principal))
            return false;
        var edge = context.RequestServices.GetRequiredService<EdgeGatewayPolicy>();
        if (!edge.IsGateway(context))
            return false;
        if (!Guid.TryParse(principal.FindFirst("sub")?.Value, out var userId))
            return false;
        return await context.RequestServices.GetRequiredService<IPartnerScope>()
            .IsPartnerUserAsync(userId, cancellationToken);
    }
}

/// <summary>Cookie and OIDC wiring for the BFF (ADR-0025), all from the box — no Duende.BFF (ADR-0050).</summary>
public static class BffAuthentication
{
    public const string OidcScheme = "oidc";

    public static IServiceCollection AddBffAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddHttpContextAccessor();
        services.AddHttpClient();
        services.AddMemoryCache();
        services.AddSingleton<BackchannelLogoutValidator>();
        services.AddSingleton<IBffSessionStatus, KeycloakSessionStatus>();
        services.AddBffSessionStore(sp => sp.GetRequiredService<IConfiguration>()["Access:ConnectionString"]
            ?? throw new InvalidOperationException("Access:ConnectionString is required (BFF session store)."));
        services.AddUserPreferencesStore(sp => sp.GetRequiredService<IConfiguration>()["Access:ConnectionString"]
            ?? throw new InvalidOperationException("Access:ConnectionString is required (user preferences store)."));

        services.AddSingleton<BffTicketStore>();

        var protection = services.AddDataProtection().SetApplicationName("EgxGenesis.Bff");
        if (configuration["Auth:KeyRingDirectory"] is { Length: > 0 } keyRing)
        {
            var certificatePath = configuration["Auth:KeyRingCertificatePath"]
                ?? throw new InvalidOperationException("A shared key ring needs an encryption certificate.");
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath, configuration["Auth:KeyRingCertificatePassword"]);
            protection.PersistKeysToFileSystem(new DirectoryInfo(keyRing)).ProtectKeysWithCertificate(certificate);
        }

        // The antiforgery cookie stays HTTP-only. The SPA sends the separate request token
        // from /bff/csrf in a header; Sign out is a top-level form POST (the browser must
        // follow Keycloak's end-session redirect), and a navigation cannot set a header, so
        // the same token is accepted in the standard form field.
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "__Host-egxg.csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.HeaderName = "X-CSRF-Token";
            options.SuppressReadingTokenFromFormBody = false;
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
            // HTTP-only, Secure and SameSite=Lax. Each Application has its own cookie.
            options.Cookie.Name = "__Host-egxg.session";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;

            const string sessionHost = "egx.session.host";
            options.Events.OnSigningIn = async context =>
            {
                context.Properties.Items[sessionHost] = context.Request.Host.Host;
                // ADR-0023: every completed login lands in the tamper-evident audit (issue #58).
                await BffEndpoints.RecordAuditAsync(context.HttpContext, context.Principal, "login");
            };
            options.Events.OnValidatePrincipal = async context =>
            {
                if (!context.Properties.Items.TryGetValue(sessionHost, out var host)
                    || !string.Equals(host, context.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
                {
                    context.RejectPrincipal();
                    return;
                }
                if (context.Principal is not null
                    && await GatewayMfa.RequiresCodeAsync(context.HttpContext, context.Principal,
                        context.HttpContext.RequestAborted))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            };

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
        .AddOpenIdConnect(OidcScheme, _ => { });

        services.AddOptions<OpenIdConnectOptions>(OidcScheme)
            .Configure<IConfiguration, IHostEnvironment>((options, configuration, environment) =>
            {
                var authority = configuration["Auth:Authority"];
                var clientId = configuration["Auth:ClientId"];
                var clientSecret = configuration["Auth:ClientSecret"];
                var requireHttps = configuration.GetValue("Auth:RequireHttpsMetadata", true);
                if (!requireHttps && !environment.IsDevelopment())
                    throw new InvalidOperationException("Only Development can disable HTTPS for OIDC.");
                if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)
                    || !Uri.TryCreate(authority, UriKind.Absolute, out var issuer)
                    || (issuer.Scheme != "https" && (requireHttps || issuer.Scheme != "http")))
                    throw new InvalidOperationException("Auth must specify a valid OIDC authority and confidential client.");

                options.Authority = authority;
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.RequireHttpsMetadata = requireHttps;

                options.ResponseType = "code";
                options.UsePkce = true;
                options.MapInboundClaims = false; // keep Keycloak's claim names (sub, name, department…)
                options.SaveTokens = true; // tokens live in the server-side ticket, never the browser
                options.TokenValidationParameters.NameClaimType = "name";
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    if (context.Properties.Items.ContainsKey(GatewayMfa.PromptLoginItem))
                        context.ProtocolMessage.Prompt = "login";
                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = async context =>
                {
                    if (context.Principal is null
                        || !await GatewayMfa.RequiresCodeAsync(context.HttpContext, context.Principal,
                            context.HttpContext.RequestAborted))
                        return;

                    if (!context.Properties.Items.ContainsKey(GatewayMfa.PromptLoginItem))
                    {
                        var retry = new AuthenticationProperties
                        {
                            RedirectUri = BffEndpoints.IsLocalReturnUrl(context.Properties.RedirectUri)
                                ? context.Properties.RedirectUri
                                : "/",
                        };
                        retry.Items[GatewayMfa.PromptLoginItem] = "1";
                        context.HandleResponse();
                        await context.HttpContext.ChallengeAsync(OidcScheme, retry);
                        return;
                    }

                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { error = "mfa_required" },
                        cancellationToken: context.HttpContext.RequestAborted);
                };
                options.Events.OnRedirectToIdentityProviderForSignOut = context =>
                {
                    // Keycloak can confirm RP-initiated logout using the client ID.
                    context.ProtocolMessage.IdTokenHint = null;
                    context.ProtocolMessage.ClientId = clientId;
                    return Task.CompletedTask;
                };
            })
            .ValidateOnStart();

        // The cookie handler keeps only the opaque key in the browser; the ticket itself sits in
        // the Access module's store (ITicketStore), so sessions are revocable server-side.
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .PostConfigure<IServiceProvider>(
                (options, sp) => options.SessionStore = sp.GetRequiredService<BffTicketStore>());

        return services;
    }
}
