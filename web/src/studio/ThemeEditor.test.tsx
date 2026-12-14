import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { defaultTheme, type ThemeTokens } from '../forms/themeTokens'
import { LocaleProvider } from '../i18n/LocaleProvider'
import StudioShell from './StudioShell'
import { ThemeEditor } from './ThemeEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  history.replaceState(null, '', '/')
})

test('Theme_editor_saves', async () => {
  const onSave = vi.fn(async (_theme: ThemeTokens) => {})
  render(
    <LocaleProvider initialLocale="en">
      <ThemeEditor initial={defaultTheme} bundledFonts={['Noto Sans Arabic']} onSave={onSave} />
    </LocaleProvider>,
  )

  expect(screen.getAllByText(/Pass/).length).toBe(3)
  fireEvent.change(screen.getByLabelText('Text colour'), { target: { value: '#777777' } })
  expect(screen.getByText(/4.48:1 · Below minimum/)).toBeTruthy()
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(true)

  fireEvent.change(screen.getByLabelText('Text colour'), { target: { value: '#111827' } })
  fireEvent.change(screen.getByLabelText('Name in English'), { target: { value: 'Corporate Disclosure' } })
  fireEvent.change(screen.getByLabelText('Layout Template'), { target: { value: 'portal' } })
  fireEvent.change(screen.getByLabelText('Mode'), { target: { value: 'dark' } })

  const file = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], 'logo.png', { type: 'image/png' })
  fireEvent.change(screen.getByLabelText(/Logo/), { target: { files: [file] } })
  await waitFor(() => expect(screen.getByLabelText(/Logo/)).toBeTruthy())
  await new Promise((resolve) => setTimeout(resolve, 20))

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(onSave).toHaveBeenCalledTimes(1))
  const saved = onSave.mock.calls[0][0]
  expect(saved.nameEnglish).toBe('Corporate Disclosure')
  expect(saved.layoutTemplate).toBe('portal')
  expect(saved.mode).toBe('dark')
  expect(saved.logo.contentType).toBe('image/png')
  expect(saved.logo.base64).toBeTruthy()
})

test('Studio route /studio/{slug}/Theme/theme saves a new Theme draft', async () => {
  const json = (body: unknown, status = 200) =>
    new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
  let putBody: Record<string, unknown> | undefined
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/bff/user') return json({}, 401)
    if (url === '/api/design/applications')
      return json({ applications: [{ id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] }] })
    if (url === '/api/design/applications/claims/definitions')
      return json({ definitions: [{ kind: 'Theme', key: 'theme', draftRevision: 0, activeVersion: null, differsFromActive: true }] })
    if (url === '/api/design/applications/claims/definitions/Theme/theme' && options?.method === 'PUT') {
      putBody = JSON.parse(String(options.body)) as Record<string, unknown>
      return json({ revision: 1 })
    }
    if (url === '/api/design/applications/claims/definitions/Theme/theme')
      return json({ error: 'no_draft' }, 404)
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  history.replaceState(null, '', '/studio/claims/Theme/theme')
  render(<StudioShell />)

  const nameEn = await screen.findByLabelText('Name in English')
  fireEvent.change(nameEn, { target: { value: 'Claims Portal' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

  await waitFor(() => expect(putBody).toBeDefined())
  expect(putBody?.expectedRevision).toBe(0)
  expect(JSON.parse(String(putBody?.content))).toMatchObject({
    nameEnglish: 'Claims Portal',
    layoutTemplate: 'sidebar',
    font: 'Noto Sans Arabic',
  })
})
