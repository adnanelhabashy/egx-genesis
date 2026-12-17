namespace EgxGenesis.Modules.Workflows;

/// <summary>Per-field access on a Human Task step (#400). Step settings only narrow the
/// Application Role's grants; they never widen them (ADR-0001, ADR-0047).</summary>
public static class StepFieldAccess
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Hidden = "hidden";
    public const string Hint = "step-field-access";

    public static (bool Read, bool Write) Effective(bool roleRead, bool roleWrite, string? stepAccess) =>
        stepAccess switch
        {
            Hidden => (false, false),
            Read => (roleRead, false),
            _ => (roleRead, roleWrite),
        };
}
