import { describe, expect, test } from 'vitest'
import { defaultTheme, themeVariables } from './themeTokens'

describe('themeVariables (ADR-0021 token → Bootstrap variable mapping)', () => {
  test('maps Theme tokens onto the Bootstrap variables the form area consumes', () => {
    const variables = themeVariables(defaultTheme)

    expect(variables['--bs-primary']).toBe(defaultTheme.primary)
    expect(variables['--bs-secondary']).toBe(defaultTheme.secondary)
    expect(variables['--bs-body-font-family']).toBe(defaultTheme.font)
    expect(variables['--bs-border-radius']).toBe(defaultTheme.cornerRadius)
  })

  test('derives the small and large radii from the theme corner radius', () => {
    const variables = themeVariables({ ...defaultTheme, cornerRadius: '1rem' })

    expect(variables['--bs-border-radius-sm']).toBe('calc(1rem * 0.75)')
    expect(variables['--bs-border-radius-lg']).toBe('calc(1rem * 1.25)')
  })

  test('keeps the egx-prefixed tokens available for the bridge stylesheet', () => {
    const variables = themeVariables(defaultTheme)

    expect(variables['--egx-primary']).toBe(defaultTheme.primary)
    expect(variables['--egx-secondary']).toBe(defaultTheme.secondary)
  })
})
