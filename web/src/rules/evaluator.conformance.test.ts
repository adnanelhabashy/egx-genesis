// @vitest-environment node
import { readFileSync } from 'node:fs'
import { describe, expect, test } from 'vitest'
import { evaluateRule, type RuleValue } from './evaluator'
import './pluginFunctions'
import type { JsonObject } from './rule-format'

interface ConformanceCase {
  name: string
  rule?: unknown
  build?: { depth?: number; op?: string; args?: number }
  data: JsonObject
  expect: { value?: unknown; error?: { code: string } }
}

const corpusUrl = new URL('../../../rules/conformance-cases.json', import.meta.url)
const corpus = JSON.parse(readFileSync(corpusUrl, 'utf8')) as { cases: ConformanceCase[] }

// Cap families are generated so the corpus pins the boundaries without 300 lines of JSON:
// build.depth: n means n levels (n - 1 nested `not` nodes around a true literal);
// build.args: n means an `and` of n true literals.
function expand(build: { depth?: number; op?: string; args?: number }): unknown {
  if (build.depth !== undefined) {
    let node: unknown = { lit: { t: 'bool', v: true } }
    for (let level = 1; level < build.depth; level++) node = { op: 'not', args: [node] }
    return node
  }
  const args = Array.from({ length: build.args ?? 0 }, () => ({ lit: { t: 'bool', v: true } }))
  return { op: build.op, args }
}

// Decimal canonical form: plain notation, no trailing zeros (System.Decimal G29 equivalent).
function canonical(v: RuleValue): unknown {
  return v.t === 'decimal' ? { t: 'decimal', v: v.v.toFixed() } : v
}

describe('Rule evaluator conformance corpus (shared with .NET)', () => {
  test(`corpus loads with ${corpus.cases.length} cases`, () => {
    expect(corpus.cases.length).toBeGreaterThan(0)
  })

  for (const c of corpus.cases) {
    test(c.name, () => {
      const result = evaluateRule(c.build ? expand(c.build) : c.rule, c.data)
      if (c.expect.error) {
        expect(result.ok, `expected an error, got ${JSON.stringify(result)}`).toBe(false)
        expect(!result.ok && result.code).toBe(c.expect.error.code)
        return
      }
      if (!result.ok) throw new Error(result.message)
      expect(canonical(result.value)).toEqual(c.expect.value)
    })
  }
})
