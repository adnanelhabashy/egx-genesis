namespace EgxGenesis.Api.Tests.Spikes.UiRtl;

/// <summary>
/// The Phase 0 gate P9 harness (issue #50): builds the web bundle and runs
/// web/tests/ui-rtl-offline.mjs — the Playwright proof that loads the
/// TanStack Table grid, the ECharts chart and the Puck editor in Arabic RTL
/// with every non-localhost request aborted (ADR-0043). The script prints
/// one JSON summary; the tests turn it into per-acceptance-criterion facts.
/// </summary>
public sealed class UiRtlOfflineSpike() : WebOfflineSpike("web/tests/ui-rtl-offline.mjs");
