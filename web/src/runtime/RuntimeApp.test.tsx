import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { t, type Locale, type StringKey } from '../i18n/strings'
import RuntimeApp from './RuntimeApp'

let lastFormTheme: unknown
vi.mock('../forms/FormRenderer', () => ({
  default: ({ theme }: { theme?: unknown }) => {
    lastFormTheme = theme
    return <div data-testid="form-renderer" />
  },
}))

afterEach(() => {
  cleanup()
  lastFormTheme = undefined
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

// #542: Home falls back to the Release's default Form, which saves a record by itself.
test('Home_refuses_a_default_Form_whose_Workflow_the_reader_may_not_start', async () => {
  window.history.replaceState(null, '', '/runtime.html')
  let startDenied = true
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/runtime/context') return Response.json({
      applicationId: 'a', userId: 'u', slug: 'hr', name: 'HR', partnerMode: 'internal',
    })
    if (url === '/api/runtime/entry-points') return Response.json({ items: [] })
    if (url.startsWith('/api/runtime/forms/')) return Response.json({
      content: JSON.stringify({ display: 'form', entity: 'Claim', components: [] }),
      submission: { entryPoints: [], startDenied },
    })
    return new Response('{}')
  }))
  const { unmount } = render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  expect(await screen.findByText(t('en', 'runtime.formStartDenied'))).toBeTruthy()
  expect(screen.queryByTestId('form-renderer')).toBeNull()
  unmount()

  startDenied = false
  render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  expect(await screen.findByTestId('form-renderer')).toBeTruthy()
})

test('Page_link_text_follows_the_language_without_a_reload', async () => {
  const pagesUrl = '/api/runtime/pages'
  const fetched: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    fetched.push(url)
    if (url === '/api/runtime/context') return new Response(JSON.stringify({
      applicationId: 'a', userId: 'u', slug: 'hr', name: 'HR', partnerMode: 'internal',
    }))
    if (url === pagesUrl) return new Response(JSON.stringify({ items: [
      { key: 'requests', title: { ar: 'الطلبات', en: 'Requests' }, order: 0 },
    ] }))
    return new Response('{}')
  }))
  render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  expect((await screen.findByRole('link', { name: 'Requests' })).getAttribute('href')).toBe('/pages/requests')
  fireEvent.keyDown(screen.getByRole('button', { name: /^Language/ }), { key: 'Enter' })
  fireEvent.click(await screen.findByRole('menuitemradio', { name: /العربية/ }))
  expect(await screen.findByRole('link', { name: 'الطلبات' })).toBeTruthy()
  expect(screen.queryByRole('link', { name: 'Requests' })).toBeNull()
  expect(fetched.filter((url) => url === pagesUrl)).toHaveLength(1)
})

test('API_menu_item_shown_when_can_invoke', async () => {
  window.history.replaceState(null, '', '/runtime.html')
  for (const locale of ['en', 'ar'] as Locale[]) {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = input instanceof Request ? input.url : String(input)
      if (url.endsWith('/api/runtime/context')) {
        return new Response(JSON.stringify({
          applicationId: 'a', userId: 'u', slug: 'hr', name: 'HR', apiMajor: 1,
          partnerMode: 'internal', canInvoke: true,
        }))
      }
      return new Response('{}')
    }))
    render(<LocaleProvider initialLocale={locale}><RuntimeApp /></LocaleProvider>)
    const link = await screen.findByRole('link', { name: t(locale, 'runtime.api') })
    expect(link.getAttribute('href')).toBe('/api/runtime/hr/v1/docs')
    expect(link.getAttribute('target')).toBe('_blank')
    cleanup()
  }

  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input)
    if (url.endsWith('/api/runtime/context')) {
      return new Response(JSON.stringify({
        applicationId: 'a', userId: 'u', slug: 'hr', name: 'HR', partnerMode: 'internal', canInvoke: false,
      }))
    }
    return new Response('{}')
  }))
  render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  await waitFor(() => expect(screen.getByRole('heading', { name: 'HR', level: 1 })).toBeTruthy())
  expect(screen.queryByRole('link', { name: t('en', 'runtime.api') })).toBeNull()
  cleanup()
})

test('Runtime_error_states_are_bilingual', async () => {
  await expectState(401, 'runtime.signIn')
  await expectState(403, 'runtime.noMembership')
  await expectState(404, 'runtime.noForm')
  await expectState(200, 'error.notFound', '/does-not-exist')

  for (const locale of ['ar', 'en'] as Locale[]) {
    expect(t(locale, 'runtime.noTasks')).toBeTruthy()
  }
})

test('Runtime_navigation_theme_reaches_form_and_shell', async () => {
  window.history.replaceState(null, '', '/runtime.html')
  const published = {
    nameArabic: 'الإفصاح', nameEnglish: 'Disclosure',
    logo: { contentType: 'image/png', base64: 'AAAA' },
    primary: '#1d4ed8', secondary: '#7c3aed', background: '#0f172a', text: '#f8fafc',
    font: 'Noto Sans Arabic', cornerRadius: '1rem', density: 'compact', mode: 'dark', layoutTemplate: 'topbar',
  }
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input)
    if (url.endsWith('/api/runtime/navigation'))
      return new Response(JSON.stringify({ theme: published, menu: [], landingPage: null }))
    if (url.endsWith('/api/runtime/forms/main'))
      return new Response(JSON.stringify({ content: JSON.stringify({ components: [] }) }))
    return new Response('{}')
  }))
  const { container } = render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)

  await waitFor(() => expect(lastFormTheme).toEqual(published))
  expect(container.querySelector('[data-shell="topbar"]')?.classList.contains('dark')).toBe(true)
})

test('Runtime_application_header_uses_theme_logo_and_localized_name_without_genesis_mark', async () => {
  window.history.replaceState(null, '', '/')
  const leaveTheme = {
    nameArabic: 'الإجازات', nameEnglish: 'leave',
    logo: { contentType: 'image/png', base64: 'AAAA' },
    primary: '#0f766e', secondary: '#b45309', background: '#ffffff', text: '#111827',
    accent: '#b8893b', surface: '#ffffff', elevation: 'soft', headerStyle: 'tinted',
    font: 'Noto Sans Arabic', cornerRadius: '0.5rem', density: 'regular', mode: 'light', layoutTemplate: 'portal',
  }
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input)
    if (url.endsWith('/api/runtime/context'))
      return new Response(JSON.stringify({ applicationId: 'a', userId: 'u', slug: 'leave', name: 'Leave', partnerMode: 'internal' }))
    if (url.endsWith('/api/runtime/navigation'))
      return new Response(JSON.stringify({ theme: leaveTheme, menu: [], landingPage: null }))
    return new Response('{}')
  }))

  const { container } = render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  await waitFor(() => expect(screen.getByRole('heading', { name: 'leave', level: 1 })).toBeTruthy())
  const header = container.querySelector('header')!
  const img = header.querySelector('img')
  expect(img).toBeTruthy()
  expect(img?.getAttribute('src')).toBe('data:image/png;base64,AAAA')
  expect(header.querySelector('svg path[fill-rule="evenodd"]')).toBeNull()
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

test('Partner_admin_routes_render_bilingually', async () => {
  const partnerId = '11111111-1111-1111-1111-111111111111'
  for (const locale of ['en', 'ar'] as Locale[]) {
    const fetchMock = vi.fn(async (url: string) => {
      if (url === '/bff/user') return new Response(JSON.stringify({ groups: ['egx-admins'] }))
      if (url === '/api/admin/partners') return new Response(JSON.stringify({ items: [] }))
      if (url === `/api/partners/${partnerId}/users`) return new Response(JSON.stringify({ items: [] }))
      return new Response('{}', { status: 404 })
    })
    vi.stubGlobal('fetch', fetchMock)
    window.history.replaceState(null, '', '/admin')
    const view = render(<LocaleProvider initialLocale={locale}><RuntimeApp /></LocaleProvider>)
    expect((await screen.findByRole('link', { name: t(locale, 'partners.title') })).getAttribute('href'))
      .toBe('/admin/partners')
    view.unmount()
    cleanup()

    window.history.replaceState(null, '', '/admin/partners')
    const partnersView = render(<LocaleProvider initialLocale={locale}><RuntimeApp /></LocaleProvider>)
    expect(await screen.findByRole('button', { name: t(locale, 'partners.create') })).toBeTruthy()
    partnersView.unmount()
    cleanup()

    // A Partner Administrator is not in egx-admins; the Partner route still reaches the API.
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/bff/user') return new Response(JSON.stringify({ groups: [] }))
      if (url === `/api/partners/${partnerId}/users`) return new Response(JSON.stringify({ items: [] }))
      return new Response('{}', { status: 404 })
    }))
    window.history.replaceState(null, '', `/admin/partners/${partnerId}`)
    render(<LocaleProvider initialLocale={locale}><RuntimeApp /></LocaleProvider>)
    expect(await screen.findByRole('button', { name: t(locale, 'partnerUsers.invite') })).toBeTruthy()
    cleanup()
  }
  window.history.replaceState(null, '', '/runtime.html')
})
