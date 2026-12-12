import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { t, type Locale, type StringKey } from '../i18n/strings'
import RuntimeApp from './RuntimeApp'

vi.mock('../forms/FormRenderer', () => ({ default: () => <div data-testid="form-renderer" /> }))

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  window.history.replaceState(null, '', '/runtime.html')
})

async function expectState(status: number, key: StringKey, path = '/runtime.html') {
  window.history.replaceState(null, '', path)
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status })))

  for (const locale of ['ar', 'en'] as Locale[]) {
    render(<LocaleProvider initialLocale={locale}><RuntimeApp formKey="main" /></LocaleProvider>)
    expect(await screen.findByText(t(locale, key))).toBeTruthy()
    if (status === 401) {
      expect(screen.getByRole('link', { name: t(locale, 'common.signIn') })).toBeTruthy()
    }
    cleanup()
  }
}

test('Runtime_error_states_are_bilingual', async () => {
  await expectState(401, 'runtime.signIn')
  await expectState(403, 'runtime.noMembership')
  await expectState(404, 'runtime.noForm')
  await expectState(200, 'error.notFound', '/does-not-exist')

  for (const locale of ['ar', 'en'] as Locale[]) {
    expect(t(locale, 'runtime.noTasks')).toBeTruthy()
  }
})
