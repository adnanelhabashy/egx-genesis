// @vitest-environment node
import { readFileSync } from 'node:fs'
import { expect, test } from 'vitest'
import './pluginFunctions'
import { evaluateRule, type RuleValue } from './evaluator'
import type { JsonObject } from './rule-format'

interface ConformanceCase {
  name: string
  rule?: { op?: string; [key: string]: unknown }
  data: JsonObject
  expect: { value?: unknown; error?: { code: string } }
}

const corpusUrl = new URL('../../../rules/conformance-cases.json', import.meta.url)
const corpus = JSON.parse(readFileSync(corpusUrl, 'utf8')) as { cases: ConformanceCase[] }

function canonical(v: RuleValue): unknown {
  return v.t === 'decimal' ? { t: 'decimal', v: v.v.toFixed() } : v
}

test('Rule_function_parity', () => {
  const cases = corpus.cases.filter((c) => c.rule?.op === 'egx_money_round')
  expect(cases.length).toBeGreaterThan(0)
  for (const c of cases) {
    const result = evaluateRule(c.rule, c.data)
    if (c.expect.error) {
      expect(result.ok, c.name).toBe(false)
      expect(!result.ok && result.code, c.name).toBe(c.expect.error.code)
      continue
    }
    if (!result.ok) throw new Error(`${c.name}: ${result.message}`)
    expect(canonical(result.value), c.name).toEqual(c.expect.value)
  }
})
