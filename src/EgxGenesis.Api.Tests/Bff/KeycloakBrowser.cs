using System.Net;
using System.Text.RegularExpressions;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Drives the BFF's real OIDC authorization-code flow without a browser (the pattern the P2 spike
/// proved): challenge on the Application subdomain, HTML form login at Keycloak, callback
/// redemption, host-only session cookie. This is the path a Business User's browser takes
/// (ADR-0025). Redirects are followed by hand so each hop stays observable.
/// </summary>
public static partial class KeycloakBrowser
{
    /// <summary>
    /// Walks the login flow for one Application subdomain and returns the BFF's response at its
    /// OIDC callback (which establishes the session cookie), whether Keycloak delivers the code
    /// by redirect (response_mode=query) or as an auto-submitting form (form_post).
    /// <see cref="LoginAttempt.UsedCredentials"/> is false when no SSO session existed and the
    /// realm served neither a login form nor a code.
    /// </summary>
    public static async Task<LoginAttempt> TryLoginAsync(
        HttpClient client, Uri loginUrl, string username, string password)
    {
        // 1. The BFF login entry point challenges; Keycloak either renders its login form or,
        //    with a live SSO session, redirects straight back with a code.
        using var challenge = await GetAsync(client, loginUrl);
        var url = Resolve(challenge.RequestMessage!.RequestUri!, RedirectOf(challenge));

        for (var hop = 0; hop < 15; hop++)
        {
            var response = await GetAsync(client, url);

            // 2. A redirect straight back to the login host means Keycloak's SSO session
            //    covers this browser: no credential form was ever served.
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.RedirectKeepVerb)
            {
                url = Resolve(url, RedirectOf(response));
                if (url.Host == loginUrl.Host)
                {
                    response.Dispose();
                    return new(true, UsedCredentials: false, await GetAsync(client, url));
                }
                response.Dispose();
                continue;
            }

            // 3. A page with a form. With a username input it is Keycloak's credential form
            //    (no SSO session): submit it once, on whichever hop of Keycloak's internal
            //    redirect chain renders it. Keycloak 26 serves the page even with a 400 status
            //    (query params it does not expect next to a PAR request_uri), so judge by
            //    content, not status. Without a username input it is the form_post
            //    authorization response: the SSO session answered, and the form carries the
            //    code to the BFF callback named in its action.
            var html = await response.Content.ReadAsStringAsync();
            if (html.Contains("<form", StringComparison.OrdinalIgnoreCase))
            {
                response.Dispose();
                var form = ParseForm(html);
                if (!html.Contains("name=\"username\"", StringComparison.Ordinal))
                {
                    var delivered = await PostFormAsync(client, Resolve(url, form.Action), form.Fields);
                    return new(true, UsedCredentials: false, delivered);
                }

                using var submitted = await PostFormAsync(client, Resolve(url, form.Action),
                    new Dictionary<string, string>(form.Fields)
                    {
                        ["username"] = username,
                        ["password"] = password,
                    });

                    if (submitted.Headers.Location is { } location)
                {
                    url = Resolve(url, location.ToString());
                    if (url.Host == loginUrl.Host)
                        return new(true, UsedCredentials: true, await GetAsync(client, url));
                    continue;
                }

                // The credential login lands as an auto-submitting form carrying the code.
                var codeForm = ParseForm(await submitted.Content.ReadAsStringAsync());
                var posted = await PostFormAsync(client, Resolve(url, codeForm.Action), codeForm.Fields);
                return new(true, UsedCredentials: true, posted);
            }

            // A non-redirect, non-form response from the realm: an error page or an unexpected status.
            return new(false, UsedCredentials: false, response);
        }

        throw new HttpRequestException("Keycloak did not complete the login redirect chain.");
    }

    public readonly record struct LoginAttempt(bool LoggedIn, bool UsedCredentials, HttpResponseMessage? Callback);

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri url)
    {
        var response = await client.GetAsync(url);
        response.RequestMessage ??= new HttpRequestMessage(HttpMethod.Get, url);
        return response;
    }

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, Uri url,
        IReadOnlyDictionary<string, string> fields)
    {
        using var content = new FormUrlEncodedContent(fields);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        var response = await client.SendAsync(request);
        response.RequestMessage = request;
        return response;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, Uri url, IReadOnlyDictionary<string, string> fields) =>
        await PostAsync(client, url, fields);

    private static string RedirectOf(HttpResponseMessage response) =>
        response.Headers.Location?.ToString()
            ?? throw new HttpRequestException($"No redirect from {response.RequestMessage!.RequestUri} "
                + $"({(int)response.StatusCode}): {response.Content.ReadAsStringAsync().Result}");
    private static Uri Resolve(Uri baseUri, string location) =>
        location.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? new Uri(location, UriKind.Absolute)
            : new Uri(baseUri, location);

    private static RealmForm ParseForm(string html)
    {
        var form = FormRegex().Match(html);
        Assert.True(form.Success, "Keycloak served no login form.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in InputRegex().Matches(form.Groups["body"].Value))
            fields[WebUtility.HtmlDecode(input.Groups["name"].Value)] =
                WebUtility.HtmlDecode(input.Groups["value"].Value);
        // The action URL is HTML-encoded on the page (&amp; between query parameters).
        return new(WebUtility.HtmlDecode(form.Groups["action"].Value), fields);
    }

    private sealed record RealmForm(string Action, IReadOnlyDictionary<string, string> Fields);

    [GeneratedRegex("""<form[^>]*action="(?<action>[^"]*)"[^>]*>(?<body>.*?)</form>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FormRegex();

    [GeneratedRegex("""<input[^>]*name="(?<name>[^"]*)"[^>]*value="(?<value>[^"]*)"[^>]*>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex InputRegex();
}
