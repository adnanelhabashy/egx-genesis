using System.Text.Json;

namespace EgxGenesis.Api.Tests.Spikes.Formio;

/// <summary>
/// The Phase 0 gate P4 harness (issue #46): builds the web bundle and runs
/// web/tests/formio-offline.mjs — the Playwright proof that loads the Form.io
/// builder and renderer with every non-localhost request aborted, in Arabic
/// RTL, themed through Bootstrap variables, under the noeval lockdown, with
/// the shared validation corpus (ADR-0003, ADR-0017, ADR-0021). The script
/// prints one JSON summary; the tests turn it into per-acceptance-criterion
/// facts. Failure of the offline or RTL facts reopens ADR-0003.
/// </summary>
public sealed class FormioOfflineSpike() : WebOfflineSpike("web/tests/formio-offline.mjs")
{
    internal bool IsNull(params string[] path) =>
        TryGet(path, out var node) && node.ValueKind == JsonValueKind.Null;

    internal bool AllCorpusCasesPass() =>
        Summary.RootElement.TryGetProperty("corpus", out var cases)
        && cases.ValueKind == JsonValueKind.Array
        && cases.GetArrayLength() > 0
        && cases.EnumerateArray().All(c => c.TryGetProperty("pass", out var pass) && pass.ValueKind == JsonValueKind.True);
}
