// @vitest-environment node
import { readFileSync } from 'node:fs'
import { describe, expect, test } from 'vitest'
import { evaluateRule, type RuleValue } from './evaluator'
import type { JsonObject } from './rule-format'

interface ConformanceCase {
  name: string
  rule: unknown
  data: JsonObject
  expect: { value?: unknown; error?: boolean }
}

const corpusUrl = new URL('../../../rules/conformance-cases.json', import.meta.url)
const corpus = JSON.parse(readFileSync(corpusUrl, 'utf8')) as { cases: ConformanceCase[] }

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
      const result = evaluateRule(c.rule, c.data)
      if (c.expect.error) {
        expect(result.ok, `expected a rule error, got ${JSON.stringify(result)}`).toBe(false)
        return
      }
      if (!result.ok) throw new Error(result.error)
      expect(canonical(result.value)).toEqual(c.expect.value)
    })
  }
})
