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

  expect(screen.getAllByText(/Pass/).length).toBeGreaterThanOrEqual(5)
  fireEvent.change(screen.getByLabelText('Text colour'), { target: { value: '#777777' } })
  expect(screen.getAllByText(/4\.48:1 · Below minimum/).length).toBeGreaterThanOrEqual(1)
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(true)

  fireEvent.change(screen.getByLabelText('Text colour'), { target: { value: '#111827' } })
  fireEvent.change(screen.getByLabelText('Accent colour'), { target: { value: '#9a6b16' } })
  fireEvent.change(screen.getByLabelText('Surface colour'), { target: { value: '#f8fafc' } })
  fireEvent.change(screen.getByLabelText('Name in English'), { target: { value: 'Corporate Disclosure' } })
  fireEvent.change(screen.getByLabelText('Layout Template'), { target: { value: 'portal' } })
  fireEvent.change(screen.getByLabelText('Mode'), { target: { value: 'dark' } })

  fireEvent.click(screen.getByRole('radio', { name: 'Lifted' }))
  fireEvent.click(screen.getByRole('radio', { name: 'Brand' }))

  const preview = screen.getByTestId('theme-live-preview')
  expect(preview.dataset.previewElevation).toBe('lifted')
  expect(preview.dataset.previewHeaderStyle).toBe('brand')
  expect(preview.dataset.previewMode).toBe('dark')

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
  expect(saved.accent).toBe('#9a6b16')
  expect(saved.surface).toBe('#f8fafc')
  expect(saved.elevation).toBe('lifted')
  expect(saved.headerStyle).toBe('brand')
  expect(saved.logo.contentType).toBe('image/png')
  expect(saved.logo.base64).toBeTruthy()
})

test('Theme_editor_blocks_save_when_accent_or_surface_contrast_fails', () => {
  const onSave = vi.fn(async (_theme: ThemeTokens) => {})
  render(
    <LocaleProvider initialLocale="en">
      <ThemeEditor initial={defaultTheme} bundledFonts={['Noto Sans Arabic']} onSave={onSave} />
    </LocaleProvider>,
  )

  // Yellow accent on white fails 3:1
  fireEvent.change(screen.getByLabelText('Accent colour'), { target: { value: '#fef08a' } })
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(true)

  // Restore valid accent, then break surface contrast (#1f2937 surface with #111827 text)
  fireEvent.change(screen.getByLabelText('Accent colour'), { target: { value: '#b8893b' } })
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(false)

  fireEvent.change(screen.getByLabelText('Surface colour'), { target: { value: '#1f2937' } })
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(true)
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
    accent: '#b8893b',
    surface: '#ffffff',
    elevation: 'soft',
    headerStyle: 'plain',
  })
})
