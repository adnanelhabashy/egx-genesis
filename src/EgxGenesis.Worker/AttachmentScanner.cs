using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using EgxGenesis.Modules.Records;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Worker;

/// <summary>
/// ClamAV over clamd's INSTREAM protocol (ADR-0028; no client dependency, finding from P10):
/// NUL-terminated command, 4-byte big-endian length-prefixed chunks, a zero length, then the
/// NUL-terminated verdict. A timeout, a closed connection or a partial reply is Failed — the
/// one thing it can never be is Clean.
/// </summary>
public sealed class ClamAvAttachmentScanner(
    string host, int port, TimeSpan timeout, ILogger<ClamAvAttachmentScanner> logger) : IAttachmentScanner
{
    public async Task<AttachmentScanVerdict> ScanAsync(Stream content, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, deadline.Token);
            await using var stream = client.GetStream();

            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), deadline.Token);
            var chunk = new byte[64 * 1024];
            var length = new byte[sizeof(uint)];
            int read;
            while ((read = await content.ReadAsync(chunk, deadline.Token)) > 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(length, (uint)read);
                await stream.WriteAsync(length, deadline.Token);
                await stream.WriteAsync(chunk.AsMemory(0, read), deadline.Token);
            }
            BinaryPrimitives.WriteUInt32BigEndian(length, 0);
            await stream.WriteAsync(length, deadline.Token);

            var verdict = await ReadVerdictAsync(stream, deadline.Token);
            if (!verdict.StartsWith("stream: ", StringComparison.Ordinal))
                throw new IOException($"Unexpected clamd verdict: '{verdict}'");
            var body = verdict["stream: ".Length..];
            if (body == "OK")
                return AttachmentScanVerdict.Clean;
            if (body.EndsWith(" FOUND", StringComparison.Ordinal))
                return AttachmentScanVerdict.Infected;
            throw new IOException($"clamd scan error: '{verdict}'");
        }
        catch (Exception exception) when (exception is SocketException or IOException or OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Scanning failed; the Attachment stays quarantined and unopenable (ADR-0028).");
            return AttachmentScanVerdict.Failed;
        }
    }

    internal static async Task<string> ReadVerdictAsync(Stream stream, CancellationToken cancellationToken)
    {
        var reply = new byte[1024];
        var length = 0;
        while (length < reply.Length)
        {
            var count = await stream.ReadAsync(reply.AsMemory(length), cancellationToken);
            if (count == 0)
                throw new IOException("clamd disconnected before the verdict terminator.");
            var terminator = Array.IndexOf(reply, (byte)0, length, count);
            if (terminator >= 0)
                return Encoding.ASCII.GetString(reply, 0, terminator);
            length += count;
        }
        throw new IOException("clamd verdict exceeded the reply limit.");
    }
}
