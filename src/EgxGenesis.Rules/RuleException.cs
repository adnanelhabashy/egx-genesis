namespace EgxGenesis.Rules;

/// <summary>A Rule evaluation error; both evaluators report error presence, not messages.</summary>
internal sealed class RuleException(string message) : Exception(message);
