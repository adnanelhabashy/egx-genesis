using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace EgxGenesis.Modules.Integrations.Connectors;

/// <summary>The Data Source <c>settings</c> keys for the SMTP kind (#94): <c>host</c>,
/// <c>port</c>, <c>from</c> (the fixed envelope sender and From header), <c>username</c>
/// (the relay auth user) and <c>allowedRecipientDomains</c> (string array). The password is
/// resolved by secret reference.</summary>
internal sealed record SmtpSourceSettings(
    string Host, int Port, string From, string Username, IReadOnlyList<string> AllowedRecipientDomains)
{
    public static bool TryParse(string json, out SmtpSourceSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Data Source settings must be a JSON object.";
                return false;
            }
            string? String(string property) =>
                root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            var host = String("host");
            var from = String("from");
            var username = String("username");
            var domains = root.TryGetProperty("allowedRecipientDomains", out var domainElement)
                && domainElement.ValueKind == JsonValueKind.Array
                ? domainElement.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!.Trim().TrimStart('@'))
                    .Where(domain => domain.Length > 0)
                    .ToArray()
                : [];
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from)
                || string.IsNullOrWhiteSpace(username)
                || !root.TryGetProperty("port", out var portElement)
                || portElement.ValueKind != JsonValueKind.Number || !portElement.TryGetInt32(out var port) || port is < 1 or > 65535
                || !MailboxAddress.TryParse(from, out _))
            {
                error = "Data Source settings must contain host, port, from and username.";
                return false;
            }
            settings = new SmtpSourceSettings(host.Trim(), port, from.Trim(), username.Trim(), domains);
            return true;
        }
        catch (JsonException)
        {
            error = "Data Source settings must be a JSON object.";
            return false;
        }
    }
}

/// <summary>The SMTP kind (#94, ADR-0024): one message per run through the relay, sent over
/// the stream <see cref="IEgressGuard.ConnectAsync"/> opens after the allowlist check. The
/// From is fixed by the Data Source, recipients outside <c>allowedRecipientDomains</c> are
/// refused before any connection, a CR or LF in <c>to</c>/<c>subject</c>/headers is refused,
/// and the password never reaches logs, exceptions or the result. Not used by #82's
/// notifications.</summary>
public sealed class SmtpConnector(IEgressGuard egress, IDataSources dataSources, ISecretStore secrets)
    : IDataSourceConnector
{
    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        // The SMTP rules are source-independent: refuse a bad Operation before any lookup.
        var errors = DataOperationValidator.Validate(operation, sourceMode: "test", sourceWritable: false);
        if (errors.Count > 0)
            return OperationResult.Refused(errors[0].Code);

        var source = await dataSources.FindAsync(applicationId, operation.DataSource, ct);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        if (!SmtpSourceSettings.TryParse(source.Settings, out var settings, out var settingsError))
            return OperationResult.InvalidResult(settingsError!);

        if (!OperationTemplates.TryFill(operation.To ?? "", input, out var to, out _))
            return OperationResult.Refused("missing_input");
        var subject = "";
        if (operation.Subject is { } subjectTemplate)
        {
            if (!OperationTemplates.TryFill(subjectTemplate, input, out subject, out _))
                return OperationResult.Refused("missing_input");
        }
        var body = "";
        if (operation.Body is { } bodyTemplate)
        {
            if (!OperationTemplates.TryFill(bodyTemplate, input, out body, out _))
                return OperationResult.Refused("missing_input");
        }

        // A CR or LF in a header value would smuggle extra SMTP commands or headers; the
        // body is MimeKit's to encode, and line breaks are normal there (#94 review).
        if (to.Contains('\r') || to.Contains('\n')
            || subject.Contains('\r') || subject.Contains('\n'))
            return OperationResult.Refused("crlf_header");

        if (!InternetAddressList.TryParse(to, out var addresses) || !addresses.Mailboxes.Any())
            return OperationResult.Refused("invalid_recipient");
        foreach (var mailbox in addresses.Mailboxes)
        {
            if (mailbox.Address is not { } address)
                return OperationResult.Refused("invalid_recipient");
            var separator = address.LastIndexOf('@');
            var domain = separator < 0 ? "" : address[(separator + 1)..];
            if (!settings!.AllowedRecipientDomains.Any(allowed =>
                    string.Equals(allowed, domain, StringComparison.OrdinalIgnoreCase)))
                return OperationResult.Refused("recipient_not_allowed");
        }

        string password;
        try
        {
            password = await secrets.ResolveAsync(source.SecretReference, ct);
        }
        catch (SecretStoreUnavailableException)
        {
            return OperationResult.Refused("secret_store_unavailable");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        try
        {
            await using var stream = await egress.ConnectAsync(source, settings!.Host, settings.Port,
                timeoutCts.Token);
            using var client = new SmtpClient
            {
                Timeout = operation.TimeoutSeconds * 1000,
            };
            // STARTTLS is taken when the relay offers it on the guard-checked stream; only
            // a relay without any TLS is sent clear (the test sink has none).
            await client.ConnectAsync(stream, settings.Host, settings.Port,
                SecureSocketOptions.StartTlsWhenAvailable, timeoutCts.Token);
            try
            {
                await client.AuthenticateAsync(System.Text.Encoding.UTF8,
                    new NetworkCredential(settings.Username, password), timeoutCts.Token);
            }
            finally
            {
                password = string.Empty;
            }
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(settings.From));
            message.To.AddRange(addresses);
            message.Subject = subject;
            message.Body = new TextPart("plain") { Text = body };
            await client.SendAsync(message, timeoutCts.Token);
            await client.DisconnectAsync(true, timeoutCts.Token);
            return OperationResult.Ok([]);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return OperationResult.Timeout();
        }
        catch (ServiceNotConnectedException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SmtpServiceNotAuthenticatedException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SmtpCommandException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (AuthenticationException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SslHandshakeException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (ProtocolException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SocketException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (IOException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
    }
}
