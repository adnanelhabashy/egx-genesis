import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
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

test('Sign_out_posts_a_form_to_the_bff', async () => {
  window.history.replaceState(null, '', '/runtime.html')
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input)
    if (url.endsWith('/bff/csrf')) return new Response(JSON.stringify({ token: 'csrf-token' }))
    if (url.endsWith('/api/runtime/context')) {
      return new Response(JSON.stringify({
        applicationId: 'a', userId: 'u', slug: 'hr', name: 'HR', partnerMode: 'internal',
      }))
    }
    return new Response('{}')
  }))
  const submit = vi.spyOn(HTMLFormElement.prototype, 'submit').mockImplementation(() => {})

  render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  fireEvent.click(screen.getByRole('button', { name: 'Sign out' }))

  // A top-level navigation, so the browser follows the BFF's redirect to Keycloak in the
  // address bar; a fetch would end the BFF session but leave Keycloak's SSO session alive.
  await waitFor(() => expect(submit).toHaveBeenCalledTimes(1))
  const form = submit.mock.instances[0] as unknown as HTMLFormElement
  expect(form.method).toBe('post')
  expect(form.getAttribute('action')).toBe('/bff/logout')
  expect(form.querySelector<HTMLInputElement>('input[name="__RequestVerificationToken"]')?.value)
    .toBe('csrf-token')
  expect(form.isConnected).toBe(true)
})
