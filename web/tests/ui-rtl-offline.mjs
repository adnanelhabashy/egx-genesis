// Phase 0 gate P9 proof (issue #50): the UI bundle loads with every asset
// bundled and every non-localhost request aborted before it reaches the
// network. The TanStack Table grid proof became the #101 runtime Grid tests;
// the Puck proof moved to the #204 Page editor (web/tests/page-editor-rtl.mjs);
// the ECharts spike became the #104 Dashboard chart card tests.
//
// Usage: node web/tests/ui-rtl-offline.mjs            (assumes `vite build` ran)
//        echo '{"port":4181}' | node web/tests/ui-rtl-offline.mjs
//
// Prints browser observations as JSON. UiRtlOfflineTests asserts the P9
// acceptance criteria. An execution error exits nonzero.
import { setTimeout as delay } from "node:timers/promises";
import { offlineReport, previewUrl, withOfflinePreview } from "./offline-browser.mjs";

const baseUrl = previewUrl(4181, "/ui-rtl.html");

const summary = {
  offline: offlineReport(),
};

try {
  await withOfflinePreview(baseUrl, summary.offline, async (page) => {
    // Let late asset loads surface before judging offline.
    await page.locator("#p9-ui-surface h1").waitFor();
    await delay(1_500);
  });
} catch (error) {
  summary.error = String(error?.stack ?? error);
}

console.log(JSON.stringify(summary, null, 2));
process.exitCode = summary.error ? 1 : 0;
