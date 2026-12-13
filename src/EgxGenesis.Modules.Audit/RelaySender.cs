using System.Net;
using System.Net.Mail;
using EgxGenesis.Persistence;

namespace EgxGenesis.Modules.Audit;

/// <summary>One plain-text relay email: a short localised message and a relative link, never
/// business content (ADR-0037).</summary>
public sealed record RelayEmail(string To, string Subject, string Body);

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
        using var message = new MailMessage(fromAddress, email.To, email.Subject, email.Body)
        {
            IsBodyHtml = false,
        };
        using var client = new SmtpClient(host, port);
        if (!string.IsNullOrWhiteSpace(username))
        {
            if (string.IsNullOrWhiteSpace(passwordSecret))
                throw new InvalidOperationException("Outbox:RelayPasswordSecret is required with Outbox:RelayUsername.");
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(
                username, await secrets.ResolveAsync(passwordSecret, ct));
        }
        await client.SendMailAsync(message, ct);
    }
}
