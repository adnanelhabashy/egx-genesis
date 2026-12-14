using System.Diagnostics;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Studio;

/// <summary>
/// Issue #204 RTL Page editor proof (web/tests/page-editor-rtl.mjs) in real Chromium
/// against the built Studio bundle: mirrored drawer, pointer and keyboard reorder,
/// breakpoints, accessibility-gated Save and Discard to the active Version. Suite=All.
/// </summary>
[Collection("web-offline-spikes")]
public sealed class PageEditorBrowserTests
{
    [Fact]
    [Trait("Suite", "All")]
    public async Task Rtl_editor_flow()
    {
        var repoRoot = FindRepoRoot();
        if (!File.Exists(Path.Combine(repoRoot, "web", "dist", "studio.html")))
        {
            await RunAsync(repoRoot, "npm", ["run", "build", "--prefix", "web"], TimeSpan.FromMinutes(3));
        }
        var output = await RunAsync(repoRoot, "node", [Path.Combine(repoRoot, "web", "tests", "page-editor-rtl.mjs")],
            TimeSpan.FromSeconds(60));
        using var summary = JsonDocument.Parse(output);
        Assert.True(summary.RootElement.TryGetProperty("error", out _) is false, output);
    }

    private static async Task<string> RunAsync(string workingDirectory, string fileName, string[] arguments,
        TimeSpan timeoutAfter)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        using var timeout = new CancellationTokenSource(timeoutAfter);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} did not finish within {timeoutAfter}.");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} failed:\n{await stdout}\n{await stderr}");
        return await stdout;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "build.sh")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
