namespace EgxGenesis.Rules;

/// <summary>A Rule evaluation error with a stable code (<see cref="RuleErrorCodes"/>) and a
/// human-readable message; only the code is compared across implementations.</summary>
internal sealed class RuleException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
