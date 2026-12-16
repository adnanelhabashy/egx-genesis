import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import AppShell from './AppShell'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('AppShell', () => {
  test('renders Arabic RTL with skip link, nav and main landmarks', () => {
    const { container } = render(
      <LocaleProvider initialLocale="ar">
        <AppShell
          title="الاستوديو"
          navLabel="التطبيقات"
          navItems={[{ href: '/studio/a', label: 'الإفصاح', current: true }]}
        >
          <h2>التعريفات</h2>
        </AppShell>
      </LocaleProvider>,
    )

    const root = container.querySelector('.egx-app') as HTMLElement
    expect(root.getAttribute('dir')).toBe('rtl')
    expect(root.getAttribute('lang')).toBe('ar')
    expect(document.documentElement.dir).toBe('rtl')
    expect(document.documentElement.lang).toBe('ar')

    const skip = screen.getByRole('link', { name: 'تخطي إلى المحتوى الرئيسي' })
    expect(skip.getAttribute('href')).toBe('#main-content')
    expect(screen.getByRole('navigation', { name: 'التطبيقات' })).toBeTruthy()
    expect(screen.getByRole('main').id).toBe('main-content')
    expect(screen.getByRole('link', { name: 'الإفصاح' }).getAttribute('aria-current')).toBe('page')
  })

  test('renders English LTR', () => {
    const { container } = render(
      <LocaleProvider initialLocale="en">
        <AppShell
          title="Studio"
          navLabel="Applications"
          navItems={[{ href: '/studio/a', label: 'Disclosure' }]}
        >
          <p>Definitions</p>
        </AppShell>
      </LocaleProvider>,
    )

    const root = container.querySelector('.egx-app') as HTMLElement
    expect(root.getAttribute('dir')).toBe('ltr')
    expect(root.getAttribute('lang')).toBe('en')
    expect(screen.getByRole('link', { name: 'Skip to main content' })).toBeTruthy()
    expect(screen.getByRole('navigation', { name: 'Applications' })).toBeTruthy()
    expect(screen.getByRole('main')).toBeTruthy()
  })

  test('collapses navigation behind a menu button on narrow screens', () => {
    render(
      <LocaleProvider initialLocale="en">
        <AppShell
          title="Studio"
          navLabel="Applications"
          navItems={[{ href: '/studio/a', label: 'Disclosure' }]}
        >
          <p>Definitions</p>
        </AppShell>
      </LocaleProvider>,
    )

    const toggle = screen.getByRole('button', { name: 'Menu' })
    expect(toggle.getAttribute('aria-expanded')).toBe('false')
    expect(screen.getByRole('navigation', { name: 'Applications' }).className).toContain('hidden')

    fireEvent.click(toggle)
    expect(toggle.getAttribute('aria-expanded')).toBe('true')
    expect(screen.getByRole('navigation', { name: 'Applications' }).className).not.toContain('hidden')

    fireEvent.keyDown(document, { key: 'Escape' })
    expect(toggle.getAttribute('aria-expanded')).toBe('false')
    expect(screen.getByRole('navigation', { name: 'Applications' }).className).toContain('hidden')
  })

  test('renders user menu avatar and theme toggle cycling system -> light -> dark', () => {
    render(
      <LocaleProvider initialLocale="en">
        <AppShell
          title="Genesis"
          userName="Fatima Hassan"
          navLabel="Navigation"
          navItems={[{ href: '/', label: 'Home', current: true }]}
        >
          <p>Workspace</p>
        </AppShell>
      </LocaleProvider>,
    )

    expect(screen.getByRole('button', { name: 'User menu' }).textContent).toContain('FH')
    const themeBtn = screen.getByRole('button', { name: /Theme:/ })
    fireEvent.click(themeBtn)
    expect(document.documentElement.classList.contains('dark')).toBe(false)
    fireEvent.click(screen.getByRole('button', { name: /Theme:/ }))
    expect(document.documentElement.classList.contains('dark')).toBe(true)
    localStorage.removeItem('genesis-theme')
    document.documentElement.classList.remove('dark')
  })
})
