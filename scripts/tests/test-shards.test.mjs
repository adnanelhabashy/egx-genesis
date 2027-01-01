import assert from "node:assert/strict";
import { test } from "node:test";
import { shardFilter, sourceFiles, testClasses, webFilter } from "../lib/test-shards.mjs";

const source = (name, body = "[Fact] public void A() { }") =>
  ({ path: `${name}.cs`, text: `namespace N;\npublic sealed class ${name}\n{\n ${body}\n}\n` });

// What `dotnet test --filter` does with the two operators the parts use.
const runs = (filter, test) => filter.includes("!~")
  ? filter.split("&").every((term) => !test.includes(term.split("!~")[1]))
  : filter.split("|").some((term) => test.includes(term.split("~")[1]));

test("every test runs in exactly one part, also one the scan does not know", () => {
  const classes = testClasses(sourceFiles());
  assert.ok(classes.filter((item) => item.hasTests).length > 100);
  const tests = [...classes.map((item) => `${item.fullName}.Some_test`), "EgxGenesis.Api.Tests.NotScannedTests.A"];
  for (const total of [1, 2, 4]) {
    const filters = Array.from({ length: total }, (_, i) => shardFilter(classes, i + 1, total));
    for (const name of tests)
      assert.equal(filters.filter((filter) => filter === "" || runs(filter, name)).length, 1, name);
  }
});

test("a class whose name starts like another is not taken with it", () => {
  const classes = testClasses([source("Order"), source("OrderTests")]);
  const filters = [1, 2].map((part) => shardFilter(classes, part, 2));
  for (const name of ["N.Order.A", "N.OrderTests.A"])
    assert.equal(filters.filter((filter) => runs(filter, name)).length, 1);
});

test("a web-only change runs the tests that use web/", () => {
  const filter = webFilter(testClasses(sourceFiles()));
  for (const name of ["StudioTests", "BffLoginTests", "ProductionBundleTests", "PageEditorBrowserTests", "FormPaletteTests"])
    assert.match(filter, new RegExp(`\\.${name}\\.`));
  assert.doesNotMatch(filter, /EntryPointStartTests/);
});

test("a part that does not exist is refused", () => {
  assert.throws(() => shardFilter([], 5, 4));
  assert.throws(() => shardFilter([], 0, 4));
});
