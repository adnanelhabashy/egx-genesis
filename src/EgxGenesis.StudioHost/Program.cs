using Microsoft.AspNetCore.Builder;

namespace EgxGenesis.StudioHost;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        // Read appsettings from the build output, so `dotnet run --project` works from any folder.
        var configuration = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        }).Configuration;
        var app = StudioHostFactory.Create(StudioHostOptions.FromConfiguration(configuration), args);
        await app.RunAsync();
    }
}
