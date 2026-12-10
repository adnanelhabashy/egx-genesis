// The high/critical gate of scripts/scan-dependencies.sh (issue #193).
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const helper = fileURLToPath(new URL("../lib/vulnerabilities.mjs", import.meta.url));

function run(kind, report) {
  const dir = mkdtempSync(join(tmpdir(), "egx-audit-"));
  const file = join(dir, "report.json");
  writeFileSync(file, typeof report === "string" ? report : JSON.stringify(report));
  return spawnSync(process.execPath, [helper, kind, file], { encoding: "utf8" });
}

function dotnetReport(severities) {
  return {
    version: 1,
    projects: [
      {
        path: "/repo/src/Example.csproj",
        frameworks: [
          {
            framework: "net10.0",
            topLevelPackages: severities.map((severity, index) => ({
              id: `Package${index}`,
              requestedVersion: "1.0.0",
              resolvedVersion: "1.0.0",
              vulnerabilities: [{ severity, advisoryurl: `https://example.test/${index}` }],
            })),
          },
        ],
      },
    ],
  };
}

// npm audit reports severities in lower case; dotnet uses title case.
test("dotnet high and critical findings fail", () => {
  const result = run("dotnet", dotnetReport(["High", "Critical"]));
  assert.equal(result.status, 1);
  assert.match(result.stdout, /high\s+Package0/);
  assert.match(result.stdout, /critical\s+Package1/);
});

test("dotnet low and moderate findings pass", () => {
  const result = run("dotnet", dotnetReport(["Low", "Moderate"]));
  assert.equal(result.status, 0);
  assert.match(result.stdout, /no high or critical/);
});

test("npm critical findings fail", () => {
  const result = run("npm", {
    auditReportVersion: 2,
    vulnerabilities: { lodash: { severity: "critical", range: "<=4.17.23", via: [] } },
  });
  assert.equal(result.status, 1);
  assert.match(result.stdout, /critical lodash/);
});

test("npm moderate findings pass", () => {
  const result = run("npm", {
    auditReportVersion: 2,
    vulnerabilities: { example: { severity: "moderate", range: "*", via: [] } },
  });
  assert.equal(result.status, 0);
});

test("a failed audit is an error, not a pass", () => {
  const result = run("npm", { error: { summary: "registry unavailable" } });
  assert.equal(result.status, 2);
  assert.match(result.stderr, /registry unavailable/);
});

test("an unreadable report is an error", () => {
  const result = run("dotnet", "not json");
  assert.equal(result.status, 2);
});
