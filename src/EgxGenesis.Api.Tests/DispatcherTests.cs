using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;

namespace EgxGenesis.Api.Tests;

public sealed class DispatcherTests
{
    [Theory]
    [InlineData("/orders/3fa85f64-5717-4562-b3fc-2c963f66afa6", true)]
    [InlineData("/orders/not-a-guid", false)]
    public void Constrained_template_matches(string path, bool matches)
    {
        var table = RouteTable.Build(Guid.NewGuid(), [OrderRoute()]);
        Assert.Equal(matches, table.Match(HttpMethod.Get, path) is not null);
    }

    [Theory]
    [InlineData("data-operation", "{\"query\":\"x\"}", false)]
    [InlineData("records", "{\"entity\":\"orders\",\"operation\":\"get\",\"extra\":1}", false)]
    [InlineData("records", "{\"entity\":\"orders\"}", false)]
    public void Invalid_endpoint_definitions_are_rejected(string mode, string target, bool async)
    {
        var json = $$"""{"method":"GET","path":"orders/{id:guid}","mode":"{{mode}}","target":{{target}},"async":{{async.ToString().ToLowerInvariant()}}}""";
        Assert.Throws<EndpointDefinitionException>(() => EndpointDefinition.Parse("get-order", JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void Async_endpoint_is_accepted()
    {
        var endpoint = EndpointDefinition.Parse("leave-request",
            JsonDocument.Parse("""
                {"method":"POST","path":"leave-request","mode":"records",
                 "target":{"entity":"orders","operation":"create"},"async":true}
                """).RootElement);
        Assert.True(endpoint.Async);
        Assert.False(endpoint.Idempotent);
    }

    [Fact]
    public async Task DataOperation_target_rejected()
    {
        var draft = new DraftDefinition(DefinitionKind.Endpoint, "get-order",
            """{"method":"GET","path":"orders/{id:guid}","mode":"data-operation","target":{"query":"q"},"async":false}""", 1);
        var errors = await DefinitionValidator.ValidateAsync(Guid.NewGuid(), [draft], null!, null!);
        Assert.Equal("get-order", Assert.Single(errors).Key);
        Assert.Equal(DefinitionKind.Endpoint, errors[0].Kind);
    }

    private static EndpointDefinition OrderRoute() => EndpointDefinition.Parse("get-order",
        JsonDocument.Parse("""
            {"method":"GET","path":"orders/{id:guid}","mode":"records",
             "target":{"entity":"orders","operation":"get"},"async":false}
            """).RootElement);
}
