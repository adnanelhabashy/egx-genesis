using System.Globalization;
using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api;

/// <summary>
/// Issue #235: re-checks a submitted Lookup key against a fresh caller of the Release-pinned
/// Data Operation through IIntegrations.RunAsync (ADR-0006, ADR-0024). The display cache is
/// never read and any non-Ok outcome fails closed.
/// </summary>
internal sealed class LookupValidator(IServiceProvider services) : ILookupValidator
{
    private const int MaxTimeoutSeconds = 30;

    public async Task<LookupCheck> ValidateAsync(Guid applicationId, int? releaseNo, string lookupKey,
        string value, JsonObject filteredSubmission, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default)
    {
        var applications = services.GetRequiredService<IApplications>();
        if (releaseNo is null)
            releaseNo = (await applications.GetActiveReleaseAsync(applicationId, cancellationToken))?.ReleaseNo;
        if (releaseNo is not { } release)
            return LookupCheck.Unavailable;

        var lookupDefinition = await applications.GetReleaseDefinitionAsync(applicationId, release,
            DefinitionKind.Lookup, lookupKey, cancellationToken);
        if (lookupDefinition is null)
            return LookupCheck.Unavailable;
        LookupDefinition lookup;
        IReadOnlyList<LookupInput> lookupInputs;
        IReadOnlyDictionary<string, string?> inputValues;
        try
        {
            lookup = LookupDefinition.Parse(lookupDefinition.Content);
            lookupInputs = DependentLookup.Parse(lookupDefinition.Content);
            inputValues = DependentLookup.InputValues(lookupDefinition.Content, filteredSubmission);
        }
        catch (InvalidOperationException)
        {
            return LookupCheck.Unavailable;
        }

        // #159: a missing or Rule-hidden parent rejects every child value.
        foreach (var input in lookupInputs)
            if (input.From == "field" && string.IsNullOrEmpty(inputValues[input.Name]))
                return LookupCheck.Missing;

        var operationDefinition = await applications.GetReleaseDefinitionAsync(applicationId, release,
            DefinitionKind.DataOperation, lookup.OperationKey, cancellationToken);
        if (operationDefinition is null
            || !DataOperationDefinition.TryParse(operationDefinition.Content, out var parsed, out _)
            || parsed is null)
            return LookupCheck.Unavailable;
        var timeoutSeconds = Math.Clamp(parsed.TimeoutSeconds, 1, MaxTimeoutSeconds);

        var lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
        var operationInput = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["lang"] = lang,
        };
        // #160: a search Lookup resolves the exact key through its declared search input.
        if (lookup.Search is { } search)
            operationInput[search.Input] = value;
        else
            operationInput["q"] = value;
        foreach (var input in lookupInputs)
            operationInput[input.Name] = inputValues[input.Name];
        var integrations = services.GetRequiredService<IIntegrations>();
        OperationResult result;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                result = await integrations.RunAsync(applicationId, lookup.OperationKey,
                    operationInput, actorId, groups, timeout.Token, releaseNo: release);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return LookupCheck.Unavailable;
            }
        }
        if (result.Outcome != OperationOutcome.Ok)
            return LookupCheck.Unavailable;

        foreach (var row in result.Rows)
            if (row.TryGetValue(lookup.ValueColumn, out var raw)
                && string.Equals(Format(raw), value, StringComparison.Ordinal))
                return LookupCheck.Found;
        return LookupCheck.Missing;
    }

    private static string Format(object? value) => value switch
    {
        null => "",
        string text => text,
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}
