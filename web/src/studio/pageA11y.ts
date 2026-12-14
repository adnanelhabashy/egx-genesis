import type { ThemeTokens } from '../forms/themeTokens'
import { t, type Locale } from '../i18n/strings'
import type { PageDefinition } from '../runtime/pageSchema'

export interface A11yIssue {
  code: 'heading_order' | 'landmark' | 'contrast' | 'keyboard_drag'
  message: string
}

function luminance(hex: string): number | null {
  const match = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(hex.trim())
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

export function checkPage(page: PageDefinition, theme: ThemeTokens, locale: Locale = 'en'): A11yIssue[] {
  const issues: A11yIssue[] = []
  const nested = new Set(Object.values(page.components).flatMap((component) => component.children))
  let previousHeading = 1

  function visit(id: string) {
    const component = page.components[id]
    if (!component) return
    const level = component.component === 'text' ? component.props.headingLevel : undefined
    if (typeof level === 'number' && Number.isInteger(level) && level >= 1 && level <= 6) {
      if (level > previousHeading + 1) {
        issues.push({
          code: 'heading_order',
          message: t(locale, 'page.a11y.headingOrder')
            .replace('{id}', id)
            .replace('{from}', String(previousHeading))
            .replace('{to}', String(level)),
        })
      }
      previousHeading = Math.max(previousHeading, level)
    }
    component.children.forEach(visit)
  }

  Object.keys(page.components).filter((id) => !nested.has(id)).forEach(visit)

  const ratio = contrastRatio(theme.primary, '#ffffff')
  if (ratio === null || ratio < 4.5) {
    issues.push({
      code: 'contrast',
      message: t(locale, 'page.a11y.contrast')
        .replace('{color}', theme.primary)
        .replace('{ratio}', ratio === null ? '0' : ratio.toFixed(2)),
    })
  }
  return issues
}
