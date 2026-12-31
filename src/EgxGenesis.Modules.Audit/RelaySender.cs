using System.Net;
using System.Net.Mail;
using EgxGenesis.Persistence;

namespace EgxGenesis.Modules.Audit;

/// <summary>One embedded email image (T11): referenced by <c>cid:</c> from the HTML part and
/// attached as a linked resource; never fetched remotely.</summary>
public sealed record RelayImage(string ContentId, string ContentType, byte[] Bytes);

/// <summary>One relay email: a short localised message and a relative link, never
/// business content (ADR-0037). <see cref="HtmlBody"/> with <see cref="Images"/> is used only
/// by the Admin-designed approval email (T11); the default is plain text.</summary>
public sealed record RelayEmail(string To, string Subject, string Body,
    string? HtmlBody = null, IReadOnlyList<RelayImage>? Images = null);

/// <summary>The only email path (#82, ADR-0037). A failure leaves the caller's rows
/// untouched: the relay worker owns retries and state.</summary>
public interface IRelaySender
{
    Task SendAsync(RelayEmail email, CancellationToken ct);
}

/// <summary>EGX's mail relay over built-in <see cref="SmtpClient"/>, so no package is added:
/// SMTP only, plain text only, no attachments, <c>From</c> always the configured address.
/// The relay password is a secret reference resolved at send time (ADR-0046), never stored,
/// logged or written to the outbox.</summary>
public sealed class SmtpRelaySender(
    string host, int port, string fromAddress, string? username, string? passwordSecret,
    ISecretStore secrets) : IRelaySender
{
    public async Task SendAsync(RelayEmail email, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromAddress);
        using var client = new SmtpClient(host, port);
        if (!string.IsNullOrWhiteSpace(username))
        {
            if (string.IsNullOrWhiteSpace(passwordSecret))
                throw new InvalidOperationException("Outbox:RelayPasswordSecret is required with Outbox:RelayUsername.");
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(
                username, await secrets.ResolveAsync(passwordSecret, ct));
        }

        if (email.HtmlBody is null)
        {
            using var plain = new MailMessage(fromAddress, email.To, email.Subject, email.Body)
            {
                IsBodyHtml = false,
            };
            await client.SendMailAsync(plain, ct);
            return;
        }

        // The designed approval email: multipart/alternative with embedded cid images.
        var streams = new List<MemoryStream>();
        try
        {
            using var message = new MailMessage(fromAddress, email.To, email.Subject, email.Body)
            {
                IsBodyHtml = false,
            };
            var htmlView = AlternateView.CreateAlternateViewFromString(
                email.HtmlBody, null, "text/html");
            foreach (var image in email.Images ?? [])
            {
                var stream = new MemoryStream(image.Bytes, writable: false);
                streams.Add(stream);
                htmlView.LinkedResources.Add(new LinkedResource(stream, image.ContentType)
                {
                    ContentId = image.ContentId,
                });
            }
            message.AlternateViews.Add(htmlView);
            await client.SendMailAsync(message, ct);
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync();
        }
    }
}
