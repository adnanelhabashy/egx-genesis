// Reads the JSON report from `dotnet list package --vulnerable` or `npm audit`
// and fails on high or critical findings (issue #193, ADR-0039). Lower
// severities are listed but do not fail the build.
//
// usage: node scripts/lib/vulnerabilities.mjs dotnet|npm <report.json>
import { readFileSync } from "node:fs";

const failOn = new Set(["high", "critical"]);
const [, , kind, file] = process.argv;

if (!["dotnet", "npm"].includes(kind) || !file) {
  console.error("usage: vulnerabilities.mjs dotnet|npm <report.json>");
  process.exit(2);
}

function readReport() {
  try {
    return JSON.parse(readFileSync(file, "utf8"));
  } catch (error) {
    console.error(`${kind}: cannot read the audit report: ${error.message}`);
    process.exit(2);
  }
}

function dotnetFindings(report) {
  const findings = [];
  for (const project of report.projects ?? []) {
    for (const framework of project.frameworks ?? []) {
      for (const group of ["topLevelPackages", "transitivePackages"]) {
        for (const pkg of framework[group] ?? []) {
          for (const vulnerability of pkg.vulnerabilities ?? []) {
            findings.push({
              package: pkg.id,
              version: pkg.resolvedVersion,
              severity: String(vulnerability.severity ?? "").toLowerCase(),
              advisory: vulnerability.advisoryurl,
              project: project.path,
            });
          }
        }
      }
    }
  }
  return findings;
}

function npmFindings(report) {
  return Object.entries(report.vulnerabilities ?? {}).map(([name, vulnerability]) => ({
    package: name,
    version: vulnerability.range,
    severity: String(vulnerability.severity ?? "").toLowerCase(),
    advisory:
      (vulnerability.via ?? []).find((via) => typeof via === "object" && via.url)?.url ?? "",
  }));
}

const report = readReport();
if (report.error) {
  console.error(`${kind}: the audit did not run: ${report.error.summary ?? JSON.stringify(report.error)}`);
  process.exit(2);
}

const findings = kind === "dotnet" ? dotnetFindings(report) : npmFindings(report);
const failing = findings.filter((finding) => failOn.has(finding.severity));

for (const finding of findings) {
  const where = finding.project ? ` (${finding.project})` : "";
  const advisory = finding.advisory ? ` ${finding.advisory}` : "";
  console.log(
    `${kind}: ${finding.severity.padEnd(8)} ${finding.package} ${finding.version ?? ""}${where}${advisory}`,
  );
}

if (failing.length > 0) {
  console.error(`${kind}: ${failing.length} high or critical ${failing.length === 1 ? "vulnerability" : "vulnerabilities"}`);
  process.exit(1);
}

console.log(`${kind}: no high or critical vulnerabilities`);
