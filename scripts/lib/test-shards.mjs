// Prints the `dotnet test` filter of one part of the .NET tests (#558).
//   node scripts/lib/test-shards.mjs 2/4   part 2 of 4
//   node scripts/lib/test-shards.mjs web   the tests that use web/, for a web-only change
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

// Seconds per class on CI, set-up included, measured on run 53190277005. Only the balance
// depends on them: a class that is missing here still runs.
const seconds = {
  TwoHostElsaClusterTests: 89, HumanTaskRestartTests: 69, WorkflowRecordActivityTests: 69,
  PublishRollbackTests: 46, BuildersDemoTests: 42, HumanTaskStepElsaTests: 41, StudioTests: 26,
  ReportingViewTests: 26, SessionEndingTests: 23, AttachmentTests: 22, ServiceIdentityTests: 19,
  DataSourcesApiTests: 18, ManagerAssignmentTests: 18, EntryPointStartTests: 17, PartnerMfaTests: 16,
  DispatcherApiTests: 14, StorageSwitchRouteTests: 14, KeycloakProvisioningTests: 13,
  LookupRouteTests: 12, ExecutionTests: 12, LookupSubmitTests: 11, TypeAheadTests: 11,
};
const otherSeconds = 4;

/** Test classes named in the sources: `files` is [{ path, text }]. */
export function testClasses(files) {
  const found = new Map();
  for (const { text } of files) {
    const scope = /^namespace ([\w.]+)/m.exec(text)?.[1];
    if (!scope) continue;
    const usesWeb = /\bweb\/|"web"|--prefix web|playwright/i.test(text);
    for (const [, name] of text.matchAll(/^(?:public |internal |sealed |abstract |partial )*class (\w+)/gm)) {
      const fullName = `${scope}.${name}`;
      found.set(fullName, { fullName, name, usesWeb: usesWeb || (found.get(fullName)?.usesWeb ?? false),
        hasTests: /\[(?:Skippable)?(?:Fact|Theory)\b/.test(text) || (found.get(fullName)?.hasTests ?? false) });
    }
  }
  return [...found.values()].sort((a, b) => (a.fullName < b.fullName ? -1 : 1));
}

/** The last part is "everything the other parts did not take", so no test can be left out
 *  by a class this file fails to see, and none can run twice. */
export function shardFilter(classes, index, total) {
  if (!(Number.isInteger(index) && Number.isInteger(total) && index >= 1 && index <= total))
    throw new Error(`No part ${index} of ${total}.`);
  const parts = Array.from({ length: total }, () => ({ load: 0, names: [] }));
  const cost = (item) => seconds[item.name] ?? otherSeconds;
  for (const item of classes.filter((candidate) => candidate.hasTests).sort((a, b) => cost(b) - cost(a))) {
    const lightest = parts.reduce((best, part) => (part.load < best.load ? part : best));
    lightest.load += cost(item);
    lightest.names.push(item.fullName);
  }
  if (index < total)
    return parts[index - 1].names.map((name) => `FullyQualifiedName~${name}.`).join("|");
  return parts.slice(0, -1).flatMap((part) => part.names)
    .map((name) => `FullyQualifiedName!~${name}.`).join("&");
}

export const webFilter = (classes) => classes.filter((item) => item.usesWeb)
  .map((item) => `FullyQualifiedName~${item.fullName}.`).join("|");

export function sourceFiles() {
  const root = fileURLToPath(new URL("../..", import.meta.url));
  return execFileSync("git", ["ls-files", "src/*Tests/*.cs"], { cwd: root, encoding: "utf8" })
    .split("\n").filter(Boolean).map((path) => ({ path, text: readFileSync(`${root}/${path}`, "utf8") }));
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const part = process.argv[2] ?? "";
  const match = /^(\d+)\/(\d+)$/.exec(part);
  if (part !== "web" && !match) {
    console.error("Usage: test-shards.mjs <n>/<total> | web");
    process.exit(2);
  }
  const classes = testClasses(sourceFiles());
  const filter = match ? shardFilter(classes, Number(match[1]), Number(match[2])) : webFilter(classes);
  console.log(filter);
}
