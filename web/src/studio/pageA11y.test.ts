import { expect, test } from 'vitest'
import { defaultTheme } from '../forms/themeTokens'
import type { PageDefinition } from '../runtime/pageSchema'
import { checkPage } from './pageA11y'

function pageWith(levels: number[]): PageDefinition {
  return {
    root: { component: 'page', props: {} },
    components: Object.fromEntries(levels.map((level, index) => [
      `t${index}`,
      { component: 'text', version: 1, props: { text: `Heading ${level}`, headingLevel: level }, children: [] },
    ])),
    roles: [],
  }
}

test('checkPage_flags_skipped_heading_levels_in_tree_order', () => {
  const issues = checkPage(pageWith([2, 4]), defaultTheme)
  expect(issues).toHaveLength(1)
  expect(issues[0].code).toBe('heading_order')
  expect(issues[0].message).toContain('t1')
  expect(checkPage(pageWith([1, 2, 3, 2]), defaultTheme)).toEqual([])
})

test('checkPage_flags_primary_color_below_4_5_contrast', () => {
  const lowContrast = { ...defaultTheme, primary: '#14b8a6' }
  const issues = checkPage(pageWith([1, 2]), lowContrast)
  expect(issues.map((issue) => issue.code)).toEqual(['contrast'])
  expect(checkPage(pageWith([1, 2]), defaultTheme)).toEqual([])
})
