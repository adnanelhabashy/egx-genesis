import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test } from 'vitest'
import { formatDate } from '../i18n/format'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { t, type Locale } from '../i18n/strings'
import OutageBanner from './OutageBanner'

afterEach(cleanup)

const notices = [
  { id: '1', startsAt: '2026-01-10T09:00:00Z', endsAt: '2026-01-10T11:00:00Z', reason: 'Database failover' },
]

test('OutageBanner_renders', () => {
  const { container } = render(<OutageBanner notices={[]} />)
  expect(container.firstChild).toBeNull()

  for (const locale of ['en', 'ar'] as Locale[]) {
    const view = render(
      <LocaleProvider initialLocale={locale}>
        <OutageBanner notices={notices} />
      </LocaleProvider>,
    )
    const status = screen.getByRole('status')
    expect(status.textContent).toContain(t(locale, 'outage.title'))
    expect(status.textContent).toContain('Database failover')
    expect(status.textContent).toContain(t(locale, 'outage.to'))
    expect(status.textContent).toContain(formatDate(locale, notices[0].startsAt))
    expect(status.textContent).toContain(formatDate(locale, notices[0].endsAt))
    expect(status.textContent).not.toContain('2026-01-10T09:00:00Z')
    expect(view.container.querySelector('h2')?.textContent).toBe(t(locale, 'outage.title'))
    view.unmount()
  }
})
