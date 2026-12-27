namespace EgxGenesis.Rules;

/// <summary>A Rule evaluation error with a stable code (<see cref="RuleErrorCodes"/>) and a
/// human-readable message; only the code is compared across implementations.</summary>
public sealed class RuleException : Exception
{
    public RuleException(string code, string message) : base(message) => Code = code;

    public string Code { get; }
}
