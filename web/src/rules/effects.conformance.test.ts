// @vitest-environment node
import { readFileSync } from 'node:fs'
import { describe, expect, test } from 'vitest'
import { sameTaggedValue, type RuleDefinition } from './definition'
import { computeRuleEffects } from './effects'
import type { RuleField } from './formData'
import type { JsonObject, TaggedValue } from './rule-format'

interface EffectsCase {
  name: string
  fields: RuleField[]
  rules: RuleDefinition[]
  data: JsonObject
  expect: {
    hidden: string[]
    required: string[]
    calculated: Record<string, TaggedValue>
    errors: { rule: string; code: string }[]
  }
}

const corpusUrl = new URL('../../../rules/effects-cases.json', import.meta.url)
const corpus = JSON.parse(readFileSync(corpusUrl, 'utf8')) as { cases: EffectsCase[] }

describe('Rule effects corpus (shared with .NET FormRules.Effects)', () => {
  test(`corpus loads with ${corpus.cases.length} cases`, () => {
    expect(corpus.cases.length).toBeGreaterThan(0)
  })

  for (const c of corpus.cases) {
    test(c.name, () => {
      const effects = computeRuleEffects(c.rules, c.fields, c.data)
      expect([...effects.hidden].sort()).toEqual([...c.expect.hidden].sort())
      expect([...effects.required].sort()).toEqual([...c.expect.required].sort())
      expect(effects.errors.map((error) => ({ rule: error.rule, code: error.code })))
        .toEqual(c.expect.errors)
      expect([...effects.calculated.keys()].sort()).toEqual(Object.keys(c.expect.calculated).sort())
      for (const [key, value] of Object.entries(c.expect.calculated)) {
        expect(sameTaggedValue(effects.calculated.get(key), value), `calculated "${key}"`).toBe(true)
      }
    })
  }
})
