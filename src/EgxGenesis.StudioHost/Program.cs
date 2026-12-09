using Microsoft.AspNetCore.Builder;

namespace EgxGenesis.StudioHost;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var configuration = WebApplication.CreateBuilder(args).Configuration;
        var app = StudioHostFactory.Create(StudioHostOptions.FromConfiguration(configuration), args);
        await app.RunAsync();
    }
}
