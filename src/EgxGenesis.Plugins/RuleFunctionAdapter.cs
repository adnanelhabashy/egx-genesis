using EgxGenesis.Rules;

namespace EgxGenesis.Plugins;

public sealed record RuleFunctionManifest(string Id, string Kind, string Function, int? Arity);

/// <summary>The trusted Rule function plugin kind (ADR-0056, #237): the manifest in code,
/// the .NET evaluator registration and the Application's enabled functions.</summary>
public sealed class RuleFunctionAdapter(IPluginRegistry plugins)
{
    private static readonly object Gate = new();

    public static RuleFunctionManifest MoneyRound { get; } =
        new("money-round", "RuleFunction", "egx_money_round", 1);

    public static PluginManifest MoneyRoundPlugin { get; } = new(
        MoneyRound.Id, "1.0.0", "MIT", "1.0.0", [])
    {
        Kind = PluginKind.RuleFunction,
        Function = MoneyRound.Function,
        Arity = MoneyRound.Arity,
    };

    /// <summary>Registers egx_money_round in the shared Rule registry, once and thread-safely.</summary>
    public static void RegisterFunctions()
    {
        lock (Gate)
        {
            if (RuleFunctions.TryGet(MoneyRound.Function, out _))
                return;
            RuleFunctions.Register(MoneyRound.Function, MoneyRound.Arity, args =>
            {
                var value = args[0];
                if (value is not RuleValue.DecimalValue d)
                    throw new RuleException(RuleErrorCodes.Type,
                        $"expected decimal, got {value.GetType().Name}");
                return new RuleValue.DecimalValue(Math.Round(d.V, 2, MidpointRounding.ToEven));
            });
        }
    }

    public async Task<IReadOnlyList<string>> EnabledFunctionsAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        var enabled = await plugins.EnabledAsync(applicationId, PluginKind.RuleFunction, cancellationToken);
        return enabled.Contains(MoneyRound.Id) ? [MoneyRound.Function] : [];
    }
}
