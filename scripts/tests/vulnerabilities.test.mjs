// The high/critical gate of scripts/scan-dependencies.sh (issue #193).
import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const helper = fileURLToPath(new URL("../lib/vulnerabilities.mjs", import.meta.url));

function run(kind, report) {
  const dir = mkdtempSync(join(tmpdir(), "egx-audit-"));
  try {
    const file = join(dir, "report.json");
    writeFileSync(file, typeof report === "string" ? report : JSON.stringify(report));
    return spawnSync(process.execPath, [helper, kind, file], { encoding: "utf8" });
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

function dotnetReport(severities, group = "topLevelPackages") {
  return {
    version: 1,
    projects: [
      {
        path: "/repo/src/Example.csproj",
        frameworks: [
          {
            framework: "net10.0",
            [group]: severities.map((severity, index) => ({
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

function npmReport(vulnerabilities) {
  return {
    auditReportVersion: 2,
    metadata: { vulnerabilities: { total: Object.keys(vulnerabilities).length } },
    vulnerabilities,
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

test("dotnet high transitive findings fail", () => {
  const result = run("dotnet", dotnetReport(["High"], "transitivePackages"));
  assert.equal(result.status, 1);
  assert.match(result.stdout, /high\s+Package0/);
});

test("dotnet audit-source problems fail even with no reported vulnerabilities", () => {
  const result = run("dotnet", {
    ...dotnetReport([]),
    problems: [{ level: "warning", text: "Audit source did not provide vulnerability data" }],
  });
  assert.equal(result.status, 2);
  assert.match(result.stderr, /did not provide vulnerability data/);
});

test("npm critical findings fail", () => {
  const result = run("npm", npmReport({ lodash: { severity: "critical", range: "<=4.17.23", via: [] } }));
  assert.equal(result.status, 1);
  assert.match(result.stdout, /critical lodash/);
});

test("npm moderate findings pass", () => {
  const result = run("npm", npmReport({ example: { severity: "moderate", range: "*", via: [] } }));
  assert.equal(result.status, 0);
});

test("an unexpected report shape fails for both scanners", () => {
  assert.equal(run("dotnet", {}).status, 2);
  assert.equal(run("npm", {}).status, 2);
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
