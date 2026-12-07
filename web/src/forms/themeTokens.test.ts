import { describe, expect, test } from 'vitest'
import { sampleTheme, themeVariables } from './themeTokens'

describe('themeVariables (ADR-0021 token → Bootstrap variable mapping)', () => {
  test('maps Theme tokens onto the Bootstrap variables the form area consumes', () => {
    const variables = themeVariables(sampleTheme)

    expect(variables['--bs-primary']).toBe(sampleTheme.primary)
    expect(variables['--bs-secondary']).toBe(sampleTheme.secondary)
    expect(variables['--bs-body-font-family']).toBe(sampleTheme.font)
    expect(variables['--bs-border-radius']).toBe(sampleTheme.cornerRadius)
  })

  test('derives the small and large radii from the theme corner radius', () => {
    const variables = themeVariables({ ...sampleTheme, cornerRadius: '1rem' })

    expect(variables['--bs-border-radius-sm']).toBe('calc(1rem * 0.75)')
    expect(variables['--bs-border-radius-lg']).toBe('calc(1rem * 1.25)')
  })

  test('keeps the egx-prefixed tokens available for the bridge stylesheet', () => {
    const variables = themeVariables(sampleTheme)

    expect(variables['--egx-primary']).toBe(sampleTheme.primary)
    expect(variables['--egx-secondary']).toBe(sampleTheme.secondary)
  })
})
