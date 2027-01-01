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

test('Shell renders Application Theme logo and name without Genesis mark', () => {
  const customTheme = {
    ...defaultTheme,
    nameArabic: 'الإجازات',
    nameEnglish: 'leave',
    primary: '#0f766e',
    secondary: '#b45309',
    accent: '#b8893b',
    surface: '#f8fafc',
    elevation: 'lifted' as const,
    headerStyle: 'brand' as const,
    mode: 'light' as const,
    layoutTemplate: 'portal' as const,
  }
  const { container } = render(
    <LocaleProvider initialLocale="en">
      <Shell
        template={customTheme.layoutTemplate}
        appName={customTheme.nameEnglish}
        logo={customTheme.logo}
        mode={customTheme.mode}
        theme={customTheme}
        showBrand={false}
        brandWordmark="Genesis"
        menu={menu}
      >
        <p>Leave content</p>
      </Shell>
    </LocaleProvider>,
  )

  const header = container.querySelector('header')!
  const img = header.querySelector('img')
  expect(img).toBeTruthy()
  expect(img?.getAttribute('src')).toBe(`data:${customTheme.logo.contentType};base64,${customTheme.logo.base64}`)
  expect(screen.getByRole('heading', { name: 'leave' })).toBeTruthy()
  expect(header.textContent).not.toContain('Genesis')
  // GenesisMark SVG path is absent when showBrand={false}
  expect(header.querySelector('svg path[fill-rule="evenodd"]')).toBeNull()

  const shellEl = container.querySelector('[data-shell="portal"]') as HTMLElement
  expect(shellEl.dataset.elevation).toBe('lifted')
  expect(shellEl.dataset.headerStyle).toBe('brand')
  expect(shellEl.style.getPropertyValue('--primary')).toBe('#0f766e')
  expect(shellEl.style.getPropertyValue('--gold')).toBe('#b8893b')
  expect(shellEl.style.getPropertyValue('--card')).toBe('#f8fafc')
})

test.each([['topbar', true], ['portal', true], ['sidebar', false]] as const)(
  'Page_links_sit_side_by_side_in_the_%s_layout: %s', (template, sideBySide) => {
    render(
      <LocaleProvider initialLocale="en">
        <Shell template={template} appName="Claims" mode="light"
          menu={[{ key: 'a', label: { ar: 'أ', en: 'First' }, path: '/runtime/pages/a' }]}>content</Shell>
      </LocaleProvider>,
    )
    const list = screen.getByRole('link', { name: 'First' }).closest('ul')!
    expect(list.classList.contains('md:flex')).toBe(sideBySide)
  })
