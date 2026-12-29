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

                // The credential login lands as an auto-submitting form carrying the code;
                // a conditional deny authenticator returns an error page with no form (#222).
                var submittedHtml = await submitted.Content.ReadAsStringAsync();
                if (!submittedHtml.Contains("<form", StringComparison.OrdinalIgnoreCase))
                    return new(false, UsedCredentials: true, null);
                var codeForm = ParseForm(submittedHtml);
                var posted = await PostFormAsync(client, Resolve(url, codeForm.Action), codeForm.Fields);
                return new(true, UsedCredentials: true, posted);
            }

            // A non-redirect, non-form response from the realm: an error page or an unexpected status.
            return new(false, UsedCredentials: false, response);
        }

        throw new HttpRequestException("Keycloak did not complete the login redirect chain.");
    }

    /// <summary>Completes a login that lands on Keycloak's TOTP enrolment (or OTP entry) page
    /// (#244), answering with a real RFC 6238 code. On enrolment the page carries the secret
    /// Keycloak generated; otherwise <paramref name="totpSecret"/> or <paramref name="totpKey"/>
    /// supplies it.</summary>
    public static async Task<LoginAttempt> TryLoginWithTotpAsync(
        HttpClient client, Uri loginUrl, string username, string password, string totpSecret,
        byte[]? totpKey = null)
    {
        var enrolledKey = totpKey;
        var otpPrompted = false;
        using var challenge = await GetAsync(client, loginUrl);
        var url = Resolve(challenge.RequestMessage!.RequestUri!, RedirectOf(challenge));

        for (var hop = 0; hop < 15; hop++)
        {
            var response = await GetAsync(client, url);
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.RedirectKeepVerb)
            {
                url = Resolve(url, RedirectOf(response));
                if (url.Host == loginUrl.Host)
                {
                    response.Dispose();
                    return new(true, UsedCredentials: true, await GetAsync(client, url), enrolledKey, otpPrompted);
                }
                response.Dispose();
                continue;
            }

            var html = await response.Content.ReadAsStringAsync();
            if (!html.Contains("<form", StringComparison.OrdinalIgnoreCase))
                return new(false, UsedCredentials: false, response);

            response.Dispose();
            var form = ParseForm(html);
            if (!html.Contains("name=\"username\"", StringComparison.Ordinal)
                && !html.Contains("name=\"totp\"", StringComparison.Ordinal)
                && !html.Contains("name=\"otp\"", StringComparison.Ordinal))
            {
                var delivered = await PostFormAsync(client, Resolve(url, form.Action), form.Fields);
                return new(true, UsedCredentials: false, delivered, OtpPrompted: otpPrompted);
            }

            var fields = new Dictionary<string, string>(form.Fields);
            if (html.Contains("name=\"username\"", StringComparison.Ordinal))
            {
                fields["username"] = username;
                fields["password"] = password;
            }
            var enrolling = fields.TryGetValue("totpSecret", out var enrolled) && enrolled.Length > 0;
            if (enrolling)
                enrolledKey = System.Text.Encoding.UTF8.GetBytes(enrolled!.Replace(" ", ""));
            else if (html.Contains("name=\"totp\"", StringComparison.Ordinal)
                     || html.Contains("name=\"otp\"", StringComparison.Ordinal))
                otpPrompted = true;
            var key = enrolledKey ?? Base32Decode(totpSecret);
            if (html.Contains("name=\"totp\"", StringComparison.Ordinal))
                fields["totp"] = TotpCode(key);
            if (html.Contains("name=\"otp\"", StringComparison.Ordinal))
            {
                // Keycloak accepts a code once; enrolment used the current one, and the policy's
                // look-around window also accepts the next.
                fields["otp"] = TotpCode(key, DateTimeOffset.UtcNow.AddSeconds(30));
            }

            using var submitted = await PostFormAsync(client, Resolve(url, form.Action), fields);
            if (submitted.Headers.Location is { } location)
            {
                url = Resolve(url, location.ToString());
                if (url.Host == loginUrl.Host)
                    return new(true, UsedCredentials: true, await GetAsync(client, url), enrolledKey, otpPrompted);
                continue;
            }

            var nextHtml = await submitted.Content.ReadAsStringAsync();
            if (nextHtml.Contains("<form", StringComparison.OrdinalIgnoreCase))
            {
                var next = ParseForm(nextHtml);
                if ((nextHtml.Contains("name=\"totp\"", StringComparison.Ordinal)
                        || nextHtml.Contains("name=\"otp\"", StringComparison.Ordinal))
                    && !next.Fields.ContainsKey("username"))
                {
                    url = Resolve(url, next.Action);
                    continue;
                }
                var posted = await PostFormAsync(client, Resolve(url, next.Action), next.Fields);
                return new(true, UsedCredentials: true, posted, enrolledKey, otpPrompted);
            }
            return new(false, UsedCredentials: true, submitted);
        }
        throw new HttpRequestException("Keycloak did not complete the MFA login redirect chain.");
    }

    /// <summary>Follows a full login chain, including BFF OIDC callback redirects, answering
    /// credential and OTP forms. Stops at the final redirect back to the application, or at a
    /// non-form refusal such as 403 <c>mfa_required</c> (#480).</summary>
    public static async Task<LoginAttempt> FollowLoginAsync(HttpClient client, Uri loginUrl,
        string username, string password, string totpSecret, byte[]? totpKey = null, int maxHops = 25)
    {
        var enrolledKey = totpKey;
        var otpPrompted = false;
        var usedCredentials = false;
        using var challenge = await GetAsync(client, loginUrl);
        var url = Resolve(challenge.RequestMessage!.RequestUri!, RedirectOf(challenge));
        var response = await GetAsync(client, url);

        for (var hop = 0; hop < maxHops; hop++)
        {
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.RedirectKeepVerb)
            {
                var requestUri = response.RequestMessage!.RequestUri!;
                var next = Resolve(requestUri, RedirectOf(response));
                if (requestUri.Host == loginUrl.Host
                    && requestUri.AbsolutePath == "/signin-oidc"
                    && next.Host == loginUrl.Host)
                    return new(true, usedCredentials, response, enrolledKey, otpPrompted, hop + 1);
                response.Dispose();
                url = next;
                response = await GetAsync(client, url);
                continue;
            }

            var html = await response.Content.ReadAsStringAsync();
            if (!html.Contains("<form", StringComparison.OrdinalIgnoreCase))
                return new(false, usedCredentials, response, enrolledKey, otpPrompted, hop + 1);

            var formUri = response.RequestMessage!.RequestUri!;
            response.Dispose();
            var form = ParseForm(html);
            var fields = new Dictionary<string, string>(form.Fields);
            if (html.Contains("name=\"username\"", StringComparison.Ordinal)
                || html.Contains("name=\"password\"", StringComparison.Ordinal))
            {
                usedCredentials = true;
                if (html.Contains("name=\"username\"", StringComparison.Ordinal))
                    fields["username"] = username;
                if (html.Contains("name=\"password\"", StringComparison.Ordinal))
                    fields["password"] = password;
            }
            else if (html.Contains("name=\"otp\"", StringComparison.Ordinal)
                     || html.Contains("name=\"totp\"", StringComparison.Ordinal))
            {
                var enrolling = fields.TryGetValue("totpSecret", out var enrolled) && enrolled.Length > 0;
                if (enrolling)
                    enrolledKey = System.Text.Encoding.UTF8.GetBytes(enrolled!.Replace(" ", ""));
                else
                    otpPrompted = true;
                var key = enrolledKey
                    ?? throw new HttpRequestException("Keycloak asked for an OTP code but no TOTP key is known.");
                if (html.Contains("name=\"totp\"", StringComparison.Ordinal))
                    fields["totp"] = TotpCode(key);
                if (html.Contains("name=\"otp\"", StringComparison.Ordinal))
                    fields["otp"] = TotpCode(key, DateTimeOffset.UtcNow.AddSeconds(30));
            }

            response = await PostFormAsync(client, Resolve(formUri, form.Action), fields);
        }

        response.Dispose();
        throw new HttpRequestException($"Keycloak did not complete the login chain within {maxHops} hops.");
    }

    /// <summary>A real MFA login (#476): enrols TOTP in one browser, then signs in from a fresh
    /// one with a code. Keycloak reports <c>amr</c> = <c>otp</c> only for a login that answered
    /// the OTP form; the enrolment login proved just the password.</summary>
    public static async Task<LoginAttempt> EnrolThenLoginWithOtpAsync(
        Func<HttpClient> createBrowser, HttpClient browser, Uri loginUrl, string username, string password)
    {
        using var enrolment = createBrowser();
        var enrolled = await TryLoginWithTotpAsync(enrolment, loginUrl, username, password, "");
        enrolled.Callback?.Dispose();
        if (!enrolled.LoggedIn || enrolled.TotpKey is null)
            return enrolled;
        return await TryLoginWithTotpAsync(browser, loginUrl, username, password, "", enrolled.TotpKey);
    }

    /// <summary>RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30-second step) for Keycloak's default policy.</summary>
    public static string TotpCode(string base32Secret, DateTimeOffset? at = null) =>
        TotpCode(Base32Decode(base32Secret), at);

    private static string TotpCode(byte[] key, DateTimeOffset? at = null)
    {
        var counter = (ulong)((at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30);
        Span<byte> message = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(message, counter);
        var hash = System.Security.Cryptography.HMACSHA1.HashData(key, message);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] Base32Decode(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bits = 0;
        var buffer = 0;
        var output = new List<byte>();
        foreach (var ch in value.TrimEnd('=').ToUpperInvariant())
        {
            if (char.IsWhiteSpace(ch))
                continue;
            var index = alphabet.IndexOf(ch);
            if (index < 0)
                throw new FormatException($"Invalid base32 secret character U+{(int)ch:X4} in '{value}'.");
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)(buffer >> bits));
            }
        }
        return output.ToArray();
    }

    public readonly record struct LoginAttempt(bool LoggedIn, bool UsedCredentials, HttpResponseMessage? Callback,
        byte[]? TotpKey = null, bool OtpPrompted = false, int Hops = 0);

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
