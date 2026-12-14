import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test } from 'vitest'
import { defaultTheme } from '../forms/themeTokens'
import { LocaleProvider } from '../i18n/LocaleProvider'
import Shell from './Shell'

afterEach(() => cleanup())

const menu = [
  { key: 'submit', label: { ar: 'تقديم', en: 'Submit' }, path: '/runtime/entry-points/submit-request' },
  { key: 'examiners', label: { ar: 'المراجعون', en: 'Examiners' }, path: '/runtime/pages/examiners' },
]

for (const template of ['sidebar', 'topbar', 'portal'] as const) {
  test(`Layout_template_applied: ${template}`, () => {
    const { container } = render(
      <LocaleProvider initialLocale="en">
        <Shell
          template={template}
          appName="Disclosure"
          logo={defaultTheme.logo}
          mode="light"
          menu={menu}
        >
          <p>Form area</p>
        </Shell>
      </LocaleProvider>,
    )

    const frame = container.querySelector('[data-layout]')
    expect(frame?.getAttribute('data-layout')).toBe(template)
    expect(screen.getByRole('heading', { name: 'Disclosure' })).toBeTruthy()
    expect(screen.getByRole('link', { name: 'Submit' }).getAttribute('href'))
      .toBe('/runtime/entry-points/submit-request')
    expect(screen.getByRole('link', { name: 'Examiners' }).getAttribute('href'))
      .toBe('/runtime/pages/examiners')
    expect(screen.getByText('Form area')).toBeTruthy()
    cleanup()
  })
}

test('Shell applies dark mode and Arabic labels', () => {
  const { container } = render(
    <LocaleProvider initialLocale="ar">
      <Shell template="sidebar" appName="الإفصاح" logo={defaultTheme.logo} mode="dark" menu={menu}>
        <p>نموذج</p>
      </Shell>
    </LocaleProvider>,
  )

  expect(container.querySelector('[data-shell="sidebar"]')?.classList.contains('dark')).toBe(true)
  expect(screen.getByRole('link', { name: 'تقديم' })).toBeTruthy()
})
