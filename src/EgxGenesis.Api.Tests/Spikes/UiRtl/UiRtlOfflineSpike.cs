using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Spikes.UiRtl;

/// <summary>
/// The Phase 0 gate P9 harness (issue #50): builds the web bundle and runs
/// web/tests/ui-rtl-offline.mjs — the Playwright proof that loads the
/// TanStack Table grid, the ECharts chart and the Puck editor in Arabic RTL
/// with every non-localhost request aborted (ADR-0043). The script prints
/// one JSON summary; the tests turn it into per-acceptance-criterion facts.
/// </summary>
public sealed class UiRtlOfflineSpike : IAsyncLifetime
{
    private readonly int port = FreePort();

    internal JsonDocument Summary { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var repoRoot = FindRepoRoot();
        var buildResult = await RunAsync(repoRoot, "npm", ["run", "build", "--prefix", "web"]);
        if (buildResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"web build failed:\n{buildResult.Output}");
        }

        var (stdout, exitCode) = await RunAsync(repoRoot, "node", ["web/tests/ui-rtl-offline.mjs"], $$"""{"port":{{port}}}""");
        Summary = JsonDocument.Parse(stdout);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"ui-rtl-offline.mjs exited with {exitCode}; summary on stdout");
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    internal string? Text(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    internal int Count(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.Array ? node.GetArrayLength() : -1;

    internal bool Flag(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.True;

    internal long Number(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind is JsonValueKind.Number ? node.GetInt64() : -1;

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

    private static async Task<(string Output, int ExitCode)> RunAsync(string workingDirectory, string fileName, string[] arguments, string? standardInput = null)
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

        using var process = Process.Start(start)!;
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput);
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw new InvalidOperationException($"{fileName} timed out");
        }

        return (await outputTask, process.ExitCode);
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
