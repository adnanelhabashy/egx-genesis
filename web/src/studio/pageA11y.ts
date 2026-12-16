import { contrastRatio, type ThemeTokens } from '../forms/themeTokens'
import { t, type Locale } from '../i18n/strings'
import type { PageDefinition } from '../runtime/pageSchema'

export { contrastRatio }

export interface A11yIssue {
  code: 'heading_order' | 'landmark' | 'contrast' | 'keyboard_drag'
  message: string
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
