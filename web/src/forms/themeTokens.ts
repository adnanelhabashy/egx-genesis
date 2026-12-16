// Application Theme tokens (ADR-0021) mapped onto Bootstrap 5 CSS variables and shell tokens.
// Mirrors EgxGenesis.Themes.ThemeDefinition; the published Theme reaches the Runtime
// through the Runtime navigation response.

import type { CSSProperties } from 'react'

export const bundledFonts = ['Noto Sans Arabic'] as const

export type LayoutTemplate = 'sidebar' | 'topbar' | 'portal'
export type ThemeElevation = 'flat' | 'soft' | 'lifted'
export type ThemeHeaderStyle = 'plain' | 'brand' | 'tinted'

export interface ThemeTokens {
  nameArabic: string
  nameEnglish: string
  logo: { contentType: string; base64: string }
  primary: string
  secondary: string
  background: string
  text: string
  accent?: string
  surface?: string
  elevation?: ThemeElevation
  headerStyle?: ThemeHeaderStyle
  font: string
  cornerRadius: string
  density: 'compact' | 'regular'
  mode: 'light' | 'dark'
  layoutTemplate: LayoutTemplate
}

export interface ResolvedThemeTokens extends ThemeTokens {
  accent: string
  surface: string
  elevation: ThemeElevation
  headerStyle: ThemeHeaderStyle
}

export const defaultTheme: ResolvedThemeTokens = {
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
  accent: '#b8893b',
  surface: '#ffffff',
  elevation: 'soft',
  headerStyle: 'plain',
  font: 'Noto Sans Arabic',
  cornerRadius: '0.5rem',
  density: 'regular',
  mode: 'light',
  layoutTemplate: 'sidebar',
}

const HEX_PATTERN = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i

export function isHexColour(value: string): boolean {
  return HEX_PATTERN.test(value.trim())
}

function luminance(hex: string): number | null {
  const match = HEX_PATTERN.exec(hex.trim())
  if (!match) return null
  const value = match[1].length === 3 ? match[1].split('').map((digit) => digit + digit).join('') : match[1]
  const [r, g, b] = [0, 2, 4].map((offset) => parseInt(value.slice(offset, offset + 2), 16) / 255)
  const linear = (channel: number) => channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4
  return 0.2126 * linear(r) + 0.7152 * linear(g) + 0.0722 * linear(b)
}

export function contrastRatio(foreground: string, background: string): number | null {
  const fg = luminance(foreground)
  const bg = luminance(background)
  if (fg === null || bg === null) return null
  return (Math.max(fg, bg) + 0.05) / (Math.min(fg, bg) + 0.05)
}

export function pickContrastForeground(background: string, light = '#ffffff', dark = '#09131f'): string {
  const lightRatio = contrastRatio(light, background) ?? 0
  const darkRatio = contrastRatio(dark, background) ?? 0
  return lightRatio >= darkRatio ? light : dark
}

export function resolveThemeTokens(theme?: Partial<ThemeTokens> | null): ResolvedThemeTokens {
  const mode = theme?.mode === 'dark' ? 'dark' : 'light'
  const background = theme?.background ?? (mode === 'dark' ? '#0b1220' : defaultTheme.background)
  const fallbackSurface = mode === 'dark' ? background : defaultTheme.surface
  const elevation: ThemeElevation = theme?.elevation === 'flat' || theme?.elevation === 'soft' || theme?.elevation === 'lifted'
    ? theme.elevation
    : defaultTheme.elevation
  const headerStyle: ThemeHeaderStyle = theme?.headerStyle === 'plain' || theme?.headerStyle === 'brand' || theme?.headerStyle === 'tinted'
    ? theme.headerStyle
    : defaultTheme.headerStyle

  return {
    nameArabic: theme?.nameArabic ?? defaultTheme.nameArabic,
    nameEnglish: theme?.nameEnglish ?? defaultTheme.nameEnglish,
    logo: theme?.logo ?? defaultTheme.logo,
    primary: theme?.primary ?? defaultTheme.primary,
    secondary: theme?.secondary ?? defaultTheme.secondary,
    background,
    text: theme?.text ?? (mode === 'dark' ? '#f8fafc' : defaultTheme.text),
    accent: theme?.accent ?? defaultTheme.accent,
    surface: theme?.surface ?? fallbackSurface,
    elevation,
    headerStyle,
    font: theme?.font ?? defaultTheme.font,
    cornerRadius: theme?.cornerRadius ?? defaultTheme.cornerRadius,
    density: theme?.density === 'compact' ? 'compact' : 'regular',
    mode,
    layoutTemplate: theme?.layoutTemplate === 'topbar' || theme?.layoutTemplate === 'portal' ? theme.layoutTemplate : 'sidebar',
  }
}

export function validateThemeTokens(theme: ThemeTokens): string[] {
  const resolved = resolveThemeTokens(theme)
  const errors: string[] = []
  if (!resolved.nameArabic.trim() || !resolved.nameEnglish.trim()) {
    errors.push('invalid_token: nameArabic and nameEnglish are required.')
  }
  const hexFields: [string, string][] = [
    ['primary', resolved.primary],
    ['secondary', resolved.secondary],
    ['background', resolved.background],
    ['text', resolved.text],
    ['accent', resolved.accent],
    ['surface', resolved.surface],
  ]
  for (const [field, value] of hexFields) {
    if (!isHexColour(value)) errors.push(`invalid_token: ${field} must be a #RGB or #RRGGBB hex value.`)
  }
  const textBg = contrastRatio(resolved.text, resolved.background)
  if (textBg !== null && textBg < 4.5) {
    errors.push(`text/background contrast ${textBg.toFixed(2)}:1 is below WCAG 2.2 AA 4.5:1.`)
  }
  const textSurface = contrastRatio(resolved.text, resolved.surface)
  if (textSurface !== null && textSurface < 4.5) {
    errors.push(`text/surface contrast ${textSurface.toFixed(2)}:1 is below WCAG 2.2 AA 4.5:1.`)
  }
  const primaryBg = contrastRatio(resolved.primary, resolved.background)
  if (primaryBg !== null && primaryBg < 3.0) {
    errors.push(`primary/background contrast ${primaryBg.toFixed(2)}:1 is below WCAG 2.2 AA 3.0:1.`)
  }
  const secondaryBg = contrastRatio(resolved.secondary, resolved.background)
  if (secondaryBg !== null && secondaryBg < 3.0) {
    errors.push(`secondary/background contrast ${secondaryBg.toFixed(2)}:1 is below WCAG 2.2 AA 3.0:1.`)
  }
  const accentBg = contrastRatio(resolved.accent, resolved.background)
  if (accentBg !== null && accentBg < 3.0) {
    errors.push(`accent/background contrast ${accentBg.toFixed(2)}:1 is below WCAG 2.2 AA 3.0:1.`)
  }
  return errors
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

function elevationShadows(elevation: ThemeElevation, isDark: boolean) {
  if (elevation === 'flat') {
    return {
      card: 'none',
      elevated: isDark ? '0 2px 8px rgba(2, 6, 23, 0.45)' : '0 2px 6px rgba(15, 23, 42, 0.06)',
    }
  }
  if (elevation === 'lifted') {
    return {
      card: isDark
        ? '0 8px 24px -4px rgba(2, 6, 23, 0.55), 0 28px 56px -18px rgba(2, 6, 23, 0.82)'
        : '0 6px 18px -4px rgba(15, 23, 42, 0.09), 0 24px 48px -16px rgba(15, 23, 42, 0.16)',
      elevated: isDark
        ? '0 12px 32px -4px rgba(2, 6, 23, 0.65), 0 36px 72px -20px rgba(2, 6, 23, 0.88)'
        : '0 10px 26px -4px rgba(15, 23, 42, 0.12), 0 32px 64px -18px rgba(15, 23, 42, 0.22)',
    }
  }
  return {
    card: isDark
      ? '0 1px 2px rgba(2, 6, 23, 0.45), 0 20px 44px -18px rgba(2, 6, 23, 0.72)'
      : '0 1px 2px rgba(15, 23, 42, 0.04), 0 12px 32px -14px rgba(15, 23, 42, 0.11)',
    elevated: isDark
      ? '0 8px 24px -4px rgba(2, 6, 23, 0.55), 0 32px 64px -20px rgba(2, 6, 23, 0.82)'
      : '0 4px 12px -2px rgba(15, 23, 42, 0.08), 0 24px 48px -16px rgba(15, 23, 42, 0.16)',
  }
}

/** Theme tokens → full Genesis shell & card CSS custom properties. */
export function shellVariables(
  theme: ThemeTokens,
  modeOverride?: 'light' | 'dark',
): CSSProperties & Record<string, string> {
  const resolved = resolveThemeTokens(theme)
  const effectiveMode = modeOverride ?? resolved.mode
  const isDark = effectiveMode === 'dark'
  // If user manually toggled to the opposite mode from the Theme's own mode, switch neutral
  // canvas/surface/text to contrast-safe mode surfaces while keeping brand palette & shape.
  const sameMode = effectiveMode === resolved.mode
  const background = sameMode ? resolved.background : (isDark ? '#0b1220' : '#f8fafc')
  const surface = sameMode ? resolved.surface : (isDark ? '#111a2b' : '#ffffff')
  const text = sameMode ? resolved.text : (isDark ? '#f8fafc' : '#0f172a')

  const primaryFg = pickContrastForeground(resolved.primary)
  const shadows = elevationShadows(resolved.elevation, isDark)
  const cardRadius = resolved.cornerRadius === '0rem' || resolved.cornerRadius === '0'
    ? '0rem'
    : `calc(${resolved.cornerRadius} * 1.5)`

  let headerBg = `color-mix(in srgb, ${surface} 88%, transparent)`
  let headerFg = text
  let headerMuted = `color-mix(in srgb, ${text} 68%, ${surface})`
  let headerBorder = `color-mix(in srgb, ${text} ${isDark ? '18%' : '12%'}, ${surface})`
  let headerControlBg = `color-mix(in srgb, ${background} 82%, transparent)`
  let headerControlBorder = `color-mix(in srgb, ${text} ${isDark ? '26%' : '20%'}, ${surface})`

  if (resolved.headerStyle === 'brand') {
    headerBg = resolved.primary
    headerFg = primaryFg
    headerMuted = `color-mix(in srgb, ${primaryFg} 80%, ${resolved.primary})`
    headerBorder = `color-mix(in srgb, ${primaryFg} 20%, ${resolved.primary})`
    headerControlBg = `color-mix(in srgb, ${primaryFg} 16%, transparent)`
    headerControlBorder = `color-mix(in srgb, ${primaryFg} 28%, transparent)`
  } else if (resolved.headerStyle === 'tinted') {
    headerBg = `color-mix(in srgb, ${resolved.primary} ${isDark ? '18%' : '10%'}, ${surface})`
    headerFg = text
    headerMuted = `color-mix(in srgb, ${text} 70%, ${surface})`
    headerBorder = `color-mix(in srgb, ${resolved.primary} 26%, ${surface})`
    headerControlBg = `color-mix(in srgb, ${surface} 84%, transparent)`
    headerControlBorder = `color-mix(in srgb, ${resolved.primary} 28%, ${surface})`
  }

  return {
    colorScheme: effectiveMode,
    fontFamily: `'${resolved.font}', ui-sans-serif, system-ui, sans-serif`,
    '--font-sans': `'${resolved.font}', ui-sans-serif, system-ui, sans-serif`,
    '--background': background,
    '--foreground': text,
    '--card': surface,
    '--card-foreground': text,
    '--popover': surface,
    '--popover-foreground': text,
    '--sidebar': surface,
    '--sidebar-foreground': text,
    '--primary': resolved.primary,
    '--primary-hover': `color-mix(in srgb, ${resolved.primary} 86%, ${text})`,
    '--primary-active': `color-mix(in srgb, ${resolved.primary} 76%, ${text})`,
    '--primary-foreground': primaryFg,
    '--primary-soft': `color-mix(in srgb, ${resolved.primary} ${isDark ? '15%' : '9%'}, transparent)`,
    '--primary-border': `color-mix(in srgb, ${resolved.primary} 28%, transparent)`,
    '--primary-gradient': `linear-gradient(180deg, color-mix(in srgb, ${resolved.primary} 88%, #ffffff) 0%, ${resolved.primary} 100%)`,
    '--primary-gradient-hover': `linear-gradient(180deg, ${resolved.primary} 0%, color-mix(in srgb, ${resolved.primary} 85%, #000000) 100%)`,
    '--brand-secondary': resolved.secondary,
    '--secondary': `color-mix(in srgb, ${resolved.secondary} ${isDark ? '20%' : '10%'}, ${surface})`,
    '--secondary-foreground': text,
    '--gold': resolved.accent,
    '--gold-soft': `color-mix(in srgb, ${resolved.accent} ${isDark ? '16%' : '12%'}, transparent)`,
    '--gold-border': `color-mix(in srgb, ${resolved.accent} 36%, transparent)`,
    '--gold-rule': `color-mix(in srgb, ${resolved.accent} 44%, transparent)`,
    '--muted': `color-mix(in srgb, ${text} ${isDark ? '9%' : '5%'}, ${background})`,
    '--muted-foreground': `color-mix(in srgb, ${text} 68%, ${background})`,
    '--accent': `color-mix(in srgb, ${resolved.primary} ${isDark ? '18%' : '10%'}, ${surface})`,
    '--accent-foreground': text,
    '--border': `color-mix(in srgb, ${text} ${isDark ? '17%' : '12%'}, ${surface})`,
    '--control-border': `color-mix(in srgb, ${text} ${isDark ? '28%' : '22%'}, ${surface})`,
    '--input': `color-mix(in srgb, ${text} ${isDark ? '34%' : '28%'}, ${surface})`,
    '--input-hover': `color-mix(in srgb, ${text} 52%, ${surface})`,
    '--input-bg': surface,
    '--ring': resolved.primary,
    '--ring-soft': `color-mix(in srgb, ${resolved.accent} 26%, transparent)`,
    '--radius': resolved.cornerRadius,
    '--card-radius': cardRadius,
    '--density': resolved.density === 'compact' ? '0.85' : '1',
    '--header-bg': headerBg,
    '--header-fg': headerFg,
    '--header-muted': headerMuted,
    '--header-border': headerBorder,
    '--header-control-bg': headerControlBg,
    '--header-control-border': headerControlBorder,
    '--pattern-stroke': `color-mix(in srgb, ${resolved.primary} 7%, transparent)`,
    '--pattern-accent': `color-mix(in srgb, ${resolved.accent} 9%, transparent)`,
    '--shadow-card': shadows.card,
    '--shadow-elevated': shadows.elevated,
    '--shadow-button': `0 4px 12px -2px color-mix(in srgb, ${resolved.primary} 28%, transparent)`,
    '--egx-primary': resolved.primary,
    '--egx-secondary': resolved.secondary,
    '--egx-accent-token': resolved.accent,
    '--egx-surface-token': surface,
  }
}
