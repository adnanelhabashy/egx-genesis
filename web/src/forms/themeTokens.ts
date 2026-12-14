// Application Theme tokens (ADR-0021) mapped onto Bootstrap 5 CSS variables.
// Mirrors EgxGenesis.Themes.ThemeDefinition; the published Theme reaches the Form
// through the Runtime navigation response, scoped to the Form section only.

import type { CSSProperties } from 'react'

export const bundledFonts = ['Noto Sans Arabic'] as const

export type LayoutTemplate = 'sidebar' | 'topbar' | 'portal'

export interface ThemeTokens {
  nameArabic: string
  nameEnglish: string
  logo: { contentType: string; base64: string }
  primary: string
  secondary: string
  background: string
  text: string
  font: string
  cornerRadius: string
  density: 'compact' | 'regular'
  mode: 'light' | 'dark'
  layoutTemplate: LayoutTemplate
}

export const defaultTheme: ThemeTokens = {
  nameArabic: 'الإفصاح',
  nameEnglish: 'Disclosure',
  logo: {
    contentType: 'image/png',
    base64: 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
  },
  primary: '#0f766e',
  secondary: '#b45309',
  background: '#ffffff',
  text: '#111827',
  font: 'Noto Sans Arabic',
  cornerRadius: '0.5rem',
  density: 'regular',
  mode: 'light',
  layoutTemplate: 'sidebar',
}

/** Theme tokens → Bootstrap 5 CSS variables set on the form area. */
export function themeVariables(theme: ThemeTokens): CSSProperties & Record<string, string> {
  return {
    '--egx-primary': theme.primary,
    '--egx-secondary': theme.secondary,
    '--bs-primary': theme.primary,
    '--bs-secondary': theme.secondary,
    '--bs-body-bg': theme.background,
    '--bs-body-color': theme.text,
    '--bs-body-font-family': `'${theme.font}', sans-serif`,
    '--bs-border-radius': theme.cornerRadius,
    '--bs-border-radius-sm': `calc(${theme.cornerRadius} * 0.75)`,
    '--bs-border-radius-lg': `calc(${theme.cornerRadius} * 1.25)`,
    '--bs-btn-border-radius': theme.cornerRadius,
  }
}
