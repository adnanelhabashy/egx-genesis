namespace EgxGenesis.Api.Tests;

public sealed class DeliberateFailureTests
{
    [Fact]
    public void Fails() => Assert.Fail("deliberate, #558");
}
