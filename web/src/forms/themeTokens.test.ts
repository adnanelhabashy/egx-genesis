import { describe, expect, test } from 'vitest'
import { defaultTheme, resolveThemeTokens, shellVariables, themeVariables, validateThemeTokens } from './themeTokens'

describe('themeVariables (ADR-0021 token → Bootstrap variable mapping)', () => {
  test('maps Theme tokens onto the Bootstrap variables the form area consumes', () => {
    const variables = themeVariables(defaultTheme)

    expect(variables['--bs-primary']).toBe(defaultTheme.primary)
    expect(variables['--bs-secondary']).toBe(defaultTheme.secondary)
    expect(variables['--bs-body-bg']).toBe(defaultTheme.background)
    expect(variables['--bs-body-color']).toBe(defaultTheme.text)
    expect(variables['--bs-body-font-family']).toBe(`'${defaultTheme.font}', sans-serif`)
    expect(variables['--bs-border-radius']).toBe(defaultTheme.cornerRadius)
  })

  test('Theme_snapshot', () => {
    const custom = {
      ...defaultTheme,
      primary: '#1d4ed8',
      secondary: '#7c3aed',
      background: '#0f172a',
      text: '#f8fafc',
      cornerRadius: '1rem',
      mode: 'dark' as const,
      layoutTemplate: 'topbar' as const,
    }
    expect(themeVariables(custom)).toMatchSnapshot()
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

  test('resolves optional Theme tokens with defaults and maps shell variables', () => {
    const legacy = {
      ...defaultTheme,
      accent: undefined,
      surface: undefined,
      elevation: undefined,
      headerStyle: undefined,
    }
    const resolved = resolveThemeTokens(legacy)
    expect(resolved.accent).toBe('#b8893b')
    expect(resolved.surface).toBe('#ffffff')
    expect(resolved.elevation).toBe('soft')
    expect(resolved.headerStyle).toBe('plain')

    const vars = shellVariables({ ...defaultTheme, headerStyle: 'brand', elevation: 'lifted', accent: '#9a6b16', surface: '#f8fafc' })
    expect(vars['--gold']).toBe('#9a6b16')
    expect(vars['--card']).toBe('#f8fafc')
    expect(vars['--header-bg']).toBe(defaultTheme.primary)
    expect(vars['--header-fg']).toBe('#ffffff')
    expect(validateThemeTokens(defaultTheme)).toEqual([])
  })
})
