using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests;

/// <summary>ADR-0018: a published Data Model may only add or relax (issue #213).</summary>
public sealed class DataModelChangesTests
{
    [Theory]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[]}""",
        "amount", "removed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"total","type":"number"}]}""",
        "amount", "removed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"string"}]}""",
        "amount", "type_changed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"number"}]}""",
        "amount", "type_changed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":10,"scale":2}]}""",
        "amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":1}]}""",
        "amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":3}]}""",
        "amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string","required":true}]}""",
        "reason", "required_without_default")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","required":false}]}""",
        """{"fields":[{"name":"amount","type":"number","required":true}]}""",
        "amount", "required_without_default")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string","required":true,"default":null}]}""",
        "reason", "required_without_default")]
    [InlineData(
        """{"fields":[{"name":"name","type":"string","maxLength":20}]}""",
        """{"fields":[{"name":"name","type":"string","maxLength":10}]}""",
        "name", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"name","type":"string"}]}""",
        """{"fields":[{"name":"name","type":"string","maxLength":10}]}""",
        "name", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"name","type":"string","minLength":1}]}""",
        """{"fields":[{"name":"name","type":"string","minLength":5}]}""",
        "name", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","max":10}]}""",
        """{"fields":[{"name":"amount","type":"number","max":5}]}""",
        "amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","min":0}]}""",
        """{"fields":[{"name":"amount","type":"number","min":1}]}""",
        "amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[]}""",
        "lines", "removed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"note","type":"string"}]}]}""",
        "lines.amount", "removed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"string"}]}]}""",
        "lines.amount", "type_changed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","max":100}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","max":10}]}]}""",
        "lines.amount", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","required":true}]}]}""",
        "lines.amount", "required_without_default")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":20,"fields":[{"name":"amount","type":"number"}]}]}""",
        "lines", "narrowed")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"minRows":1,"fields":[{"name":"amount","type":"number"}]}]}""",
        "lines", "narrowed")]
    public void Bad_changes(string previous, string next, string field, string rule)
    {
        var error = Assert.Single(DataModelChanges.Validate(previous, next));
        Assert.Equal(field, error.Field);
        Assert.Equal(rule, error.Rule);
        Assert.Equal($"{field} is not additive: {rule} (ADR-0018).", error.Message);
    }

    [Theory]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string","required":true,"default":"n/a"}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","required":false}]}""",
        """{"fields":[{"name":"amount","type":"number","required":true,"default":0}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","required":true}]}""",
        """{"fields":[{"name":"amount","type":"number","required":false}]}""")]
    [InlineData(
        """{"fields":[{"name":"name","type":"string","maxLength":10}]}""",
        """{"fields":[{"name":"name","type":"string","maxLength":40}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number","min":1,"max":5}]}""",
        """{"fields":[{"name":"amount","type":"number"}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":14,"scale":2}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":13,"scale":3}]}""")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string"}]}]}""")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","required":true}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","required":true,"default":0}]}]}""")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":100,"fields":[{"name":"amount","type":"number"}]}]}""")]
    [InlineData(
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"minRows":3,"fields":[{"name":"amount","type":"number"}]}]}""",
        """{"fields":[{"name":"lines","type":"list","maxRows":50,"minRows":1,"fields":[{"name":"amount","type":"number"}]}]}""")]
    [InlineData(
        """{"fields":[{"name":"title","type":"string"}]}""",
        """{"fields":[{"name":"title","type":"string"},{"name":"lines","type":"list","maxRows":50,"fields":[{"name":"amount","type":"number","required":true}]}]}""")]
    public void Allowed_changes(string previous, string next)
    {
        Assert.Empty(DataModelChanges.Validate(previous, next));
    }

    [Fact]
    public void One_error_per_field()
    {
        var errors = DataModelChanges.Validate(
            """{"fields":[{"name":"amount","type":"number"},{"name":"note","type":"string","maxLength":5}]}""",
            """{"fields":[{"name":"note","type":"string","maxLength":2,"required":true}]}""");
        Assert.Equal(2, errors.Count);
        Assert.Equal(("amount", "removed"), (errors[0].Field, errors[0].Rule));
        Assert.Equal(("note", "required_without_default"), (errors[1].Field, errors[1].Rule));
    }
}
