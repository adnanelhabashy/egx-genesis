// Sample Application Theme tokens (ADR-0021) mapped onto Bootstrap 5 CSS
// variables. The real platform maps a Theme Definition the same way; this is
// the Phase 0 proof that Form.io markup follows the variables.

export interface ThemeTokens {
  nameArabic: string
  nameEnglish: string
  primary: string
  secondary: string
  font: string
  cornerRadius: string
  density: 'compact' | 'regular'
  mode: 'light' | 'dark'
}

export const sampleTheme: ThemeTokens = {
  nameArabic: 'الإفصاح',
  nameEnglish: 'Disclosure',
  primary: '#0f766e',
  secondary: '#b45309',
  font: "'Geeza Pro', 'Segoe UI', system-ui, sans-serif",
  cornerRadius: '0.5rem',
  density: 'regular',
  mode: 'light',
}

/** Theme tokens → Bootstrap 5 CSS variables set on the form area. */
export function themeVariables(theme: ThemeTokens): Record<string, string> {
  return {
    '--egx-primary': theme.primary,
    '--egx-secondary': theme.secondary,
    '--bs-primary': theme.primary,
    '--bs-secondary': theme.secondary,
    '--bs-body-font-family': theme.font,
    '--bs-border-radius': theme.cornerRadius,
    '--bs-border-radius-sm': `calc(${theme.cornerRadius} * 0.75)`,
    '--bs-border-radius-lg': `calc(${theme.cornerRadius} * 1.25)`,
    '--bs-btn-border-radius': theme.cornerRadius,
  }
}
