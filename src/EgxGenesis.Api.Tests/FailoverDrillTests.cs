using System.Diagnostics;

namespace EgxGenesis.Api.Tests;

public sealed class FailoverDrillTests
{
    [Fact]
    [Trait("Suite", "Drill")]
    public async Task Completion_commits_once_across_failover()
    {
        var root = RepoRoot();
        using var process = Process.Start(new ProcessStartInfo(BashPath(),
            Path.Combine(root, "scripts/drills/failover.sh"))
        { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdout, stderr);
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        Assert.Contains("completions=1 retries=0", await stdout);
    }

    [Fact]
    public void Nightly_job_runs_the_drill()
    {
        var workflow = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "nightly-drills.yml"));
        Assert.Contains("runs-on: ubuntu-latest", workflow);
        Assert.Contains("scripts/drills/failover.sh", workflow);
    }

    private static string BashPath()
    {
        if (!OperatingSystem.IsWindows())
            return "bash";
        var gitBash = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Git", "bin", "bash.exe");
        return File.Exists(gitBash) ? gitBash : "bash";
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "scripts", "build.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
