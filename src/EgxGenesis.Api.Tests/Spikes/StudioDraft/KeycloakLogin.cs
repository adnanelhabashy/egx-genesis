using System.Net;
using System.Text.RegularExpressions;

namespace EgxGenesis.Api.Tests.Spikes.StudioDraft;

/// <summary>
/// Drives the studio's real OIDC authorization-code flow without a browser: challenge on
/// the studio host, HTML form login at Keycloak, callback redemption, session cookie.
/// This is the login path a Creator's browser takes (ADR-0026).
/// </summary>
internal static partial class KeycloakLogin
{
    public static async Task<HttpClient> LoginAsync(string studioBaseUrl, string username, string password)
    {
        var client = new HttpClient(new CookieBypassHandler())
        {
            BaseAddress = new Uri(studioBaseUrl),
        };

        // 1. The studio's login entry point challenges; Keycloak eventually renders its
        //    login form, possibly after internal redirects within the realm.
        var challenge = await GetAsync(client, "/authentication/login?returnUrl=%2F");
        var html = await FollowRealmRedirectsAsync(client, RedirectOf(challenge));

        // 2. Submit credentials to the form Keycloak rendered (plain form POST, no script).
        var form = ParseForm(html);
        var fields = new Dictionary<string, string>(form.HiddenFields, StringComparer.Ordinal);
        fields["username"] = username;
        fields["password"] = password;
        var authenticated = await PostFormAsync(client, form.Action, fields);

        // 3. The authorization response reaches the studio's OIDC callback either as a
        //    redirect with the code in the query, or as an auto-submitting form post;
        //    the studio host redeems it and establishes the session cookie.
        var callback = await DeliverAuthorizationResponseAsync(client, authenticated, studioBaseUrl);
        var signedIn = await GetAsync(client, callback);
        // 2xx = in; 3xx to the denied path = authenticated but kept outside; both mean the flow completed.
        Assert.True((int)signedIn.StatusCode < 400, $"signed-in {username}: {(int)signedIn.StatusCode} -> {signedIn.Headers.Location}");

        return client;
    }

    private static async Task<string> FollowRealmRedirectsAsync(HttpClient client, string url)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            var response = await GetAsync(client, url);
            if (response.StatusCode != HttpStatusCode.Redirect && response.StatusCode != HttpStatusCode.RedirectKeepVerb)
                return await response.Content.ReadAsStringAsync();

            url = RedirectOf(response);
        }

        throw new HttpRequestException("Keycloak kept redirecting within the realm.");
    }

    private static async Task<string> DeliverAuthorizationResponseAsync(HttpClient client, HttpResponseMessage response, string studioBaseUrl)
    {
        if (response.Headers.Location is { } location)
        {
            Assert.StartsWith(studioBaseUrl, location.ToString(), StringComparison.OrdinalIgnoreCase);
            return location.ToString();
        }

        // form_post: an auto-submitting form carrying code and state to the callback.
        var html = await response.Content.ReadAsStringAsync();
        var form = ParseForm(html);
        Assert.StartsWith(studioBaseUrl, form.Action, StringComparison.OrdinalIgnoreCase);
        await PostFormAsync(client, form.Action, form.HiddenFields);
        return "/";
    }

    /// <summary>
    /// A cookie jar that ignores the Secure flag: the throwaway realm and the spike's
    /// self-signed certificate both sit on http(s) endpoints the built-in CookieContainer
    /// refuses to replay cookies across. Sessions here live only for the length of a test.
    /// </summary>
    private sealed class CookieBypassHandler : DelegatingHandler
    {
        private readonly Dictionary<string, string> jar = new(StringComparer.Ordinal);

        public CookieBypassHandler()
            : base(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                UseCookies = false,
                AllowAutoRedirect = false,
            })
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (jar.Count > 0)
                request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(pair => $"{pair.Key}={pair.Value}")));

            var response = await base.SendAsync(request, cancellationToken);
            foreach (var header in response.Headers.NonValidated)
            {
                if (!string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var cookie in header.Value)
                {
                    var firstSegment = cookie.Split(';')[0];
                    var separator = firstSegment.IndexOf('=');
                    if (separator > 0)
                        jar[firstSegment[..separator].Trim()] = firstSegment[(separator + 1)..].Trim();
                }
            }

            return response;
        }
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var response = await client.SendAsync(request);
        return (int)response.StatusCode >= 400
            ? throw new HttpRequestException($"GET {url} returned {(int)response.StatusCode}")
            : response;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, IReadOnlyDictionary<string, string> fields)
    {
        var response = await client.PostAsync(url, new FormUrlEncodedContent(fields));
        return (int)response.StatusCode >= 400
            ? throw new HttpRequestException($"POST {url} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}")
            : response;
    }

    private static string RedirectOf(HttpResponseMessage response) =>
        response.Headers.Location?.ToString() ?? throw new HttpRequestException($"No redirect from {response.RequestMessage!.RequestUri}");

    private static (string Action, IReadOnlyDictionary<string, string> HiddenFields) ParseForm(string html)
    {
        var form = FormRegex().Match(html);
        if (!form.Success)
            throw new HttpRequestException("Keycloak rendered no form to submit.");

        var action = WebUtility.HtmlDecode(form.Groups["action"].Value);
        var fields = InputRegex()
            .Matches(form.Groups["body"].Value)
            .Select(match => new KeyValuePair<string, string>(match.Groups["name"].Value, WebUtility.HtmlDecode(match.Groups["value"].Value)))
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.Ordinal);
        return (action, fields);
    }

    [GeneratedRegex("""<form[^>]*action="(?<action>[^"]*)"[^>]*>(?<body>.*?)</form>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FormRegex();

    [GeneratedRegex("""<input[^>]*name="(?<name>[^"]*)"[^>]*value="(?<value>[^"]*)"[^>]*>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex InputRegex();
}
