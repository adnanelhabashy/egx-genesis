using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Spikes.Formio;

/// <summary>
/// The Phase 0 gate P4 harness (issue #46): builds the web bundle and runs
/// web/tests/formio-offline.mjs — the Playwright proof that loads the Form.io
/// builder and renderer with every non-localhost request aborted, in Arabic
/// RTL, themed through Bootstrap variables, under the noeval lockdown, with
/// the shared validation corpus (ADR-0003, ADR-0017, ADR-0021). The script
/// prints one JSON summary; the tests turn it into per-acceptance-criterion
/// facts. Failure of the offline or RTL facts reopens ADR-0003.
/// </summary>
public sealed class FormioOfflineSpike : IAsyncLifetime
{
    private readonly int port = FreePort();

    internal JsonDocument Summary { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var repoRoot = FindRepoRoot();
        await RunAsync(repoRoot, "npm", ["run", "build", "--prefix", "web"]);
        var stdout = await RunAsync(repoRoot, "node", ["web/tests/formio-offline.mjs"], $$"""{"port":{{port}}}""");
        Summary = JsonDocument.Parse(stdout);
    }

    public Task DisposeAsync()
    {
        Summary?.Dispose();
        return Task.CompletedTask;
    }

    internal string? Text(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    internal int Count(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.Array ? node.GetArrayLength() : -1;

    internal bool IsNull(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.Null;

    internal bool Flag(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.True;

    internal bool AllCorpusCasesPass() =>
        Summary.RootElement.TryGetProperty("corpus", out var cases)
        && cases.ValueKind == JsonValueKind.Array
        && cases.GetArrayLength() > 0
        && cases.EnumerateArray().All(c => c.TryGetProperty("pass", out var pass) && pass.ValueKind == JsonValueKind.True);

    private bool TryGet(string[] path, out JsonElement node)
    {
        node = Summary.RootElement;
        foreach (var segment in path)
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(segment, out node))
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<string> RunAsync(string workingDirectory, string fileName, string[] arguments, string? standardInput = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }

            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} did not finish within three minutes.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} {string.Join(' ', arguments)} failed:\n{await stdout}\n{await stderr}");

        return await stdout;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "build.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
