using System.Diagnostics;

namespace EgxGenesis.Api.Tests;

internal static class Eventually
{
    public static async Task WaitAsync(Func<Task<bool>> condition, string description)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (await condition())
                return;
            await Task.Delay(100);
        }
        Assert.Fail($"Timed out waiting for {description}.");
    }
}
