using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Export;

public static class ExportModule
{
    public static IServiceCollection AddExportModule(this IServiceCollection services, string connectionString) =>
        services.AddSingleton(new ApplicationPackage(connectionString));

    public static IServiceCollection AddExportModule(this IServiceCollection services,
        Func<IServiceProvider, string> connectionString) =>
        services.AddSingleton(sp => new ApplicationPackage(connectionString(sp),
            sp.GetService<FormComponentAdapter>()));
}
