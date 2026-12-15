using EgxGenesis.Modules.Integrations;
using NetArchTest.Rules;

namespace EgxGenesis.Architecture.Tests;

public class EgressArchitectureTests
{
    [Fact]
    public void Only_the_guard_creates_http_clients()
    {
        var result = Types.InAssembly(typeof(IIntegrations).Assembly)
            .That().AreNotNested()
            .And().DoNotHaveName(nameof(EgressGuard))
            .And().DoNotHaveName(nameof(OpenBaoSecretStore))
            .ShouldNot().HaveDependencyOnAny(
                "System.Net.Http.HttpClient", "System.Net.Http.SocketsHttpHandler")
            .GetResult();

        Assert.True(result.IsSuccessful,
            "Only EgressGuard may create HTTP clients: " +
            string.Join(", ", result.FailingTypes?.Select(type => type.FullName) ?? []));
    }
}
