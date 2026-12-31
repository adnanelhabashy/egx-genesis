import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { languageInfo } from '../i18n/strings'
import { MenuEditor } from './MenuEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const appDefinitions = [
  { kind: 'Page', key: 'home', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'Page', key: 'claims', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'EntryPoint', key: 'submit-claim', draftRevision: 1, activeVersion: 1, differsFromActive: false },
]

function stubFetch(draftContent: string | null, homeTitle: unknown = 'Home Page') {
  const puts: Record<string, unknown>[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: appDefinitions })
    if (url === '/api/design/applications/claims/definitions/Page/home') {
      return json({ content: JSON.stringify({ root: { props: { title: homeTitle } } }), revision: 1, canEdit: true })
    }
    if (url === '/api/design/applications/claims/definitions/Page/claims') {
      return json({ content: JSON.stringify({ root: { props: { title: 'My Claims' } } }), revision: 1, canEdit: true })
    }
    if (url === '/api/design/applications/claims/definitions/Menu/main/active') return json({}, 404)
    if (url === '/api/design/applications/claims/definitions/Menu/main') {
      if (options?.method === 'PUT') {
        const body = JSON.parse(String(options.body)) as Record<string, unknown>
        puts.push(body)
        return json({ revision: 3 })
      }
      if (draftContent === null) return json({}, 404)
      return json({ content: draftContent, revision: 2, canEdit: true })
    }
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  return puts
}

test('Menu_loads_existing_draft_and_resaves_equivalent_json', async () => {
  const initial = {
    items: [
      { key: 'home', label: { ar: 'الرئيسية', en: 'Home' }, kind: 'Page', target: 'home', order: 1 },
      { key: 'start', label: { ar: 'تقديم', en: 'Submit' }, kind: 'EntryPoint', target: 'submit-claim', order: 2 },
    ],
    defaultLandingPage: '/runtime/pages/home',
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale={languageInfo.en.tag}>
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )

  expect(await screen.findByDisplayValue('الرئيسية')).toBeTruthy()
  expect(screen.getByDisplayValue('Submit')).toBeTruthy()
  // Live preview shows English item labels
  expect(screen.getByRole('navigation', { name: 'Live sidebar preview' }).textContent).toContain('Home')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  expect(JSON.parse(String(puts[0].content))).toEqual(initial)
})

test.each([
  ['both languages', { ar: 'الرئيسية', en: 'Home' }, { ar: 'الرئيسية', en: 'Home' }],
  ['a text title', ' Home Page ', { ar: 'Home Page', en: 'Home Page' }],
  ['one language', { ar: 'الرئيسية', en: ' ' }, { ar: 'الرئيسية', en: 'الرئيسية' }],
  ['a wrongly typed title', { ar: 5 }, { ar: 'home', en: 'home' }],
])('Menu_from_pages_fills_both_labels from %s', async (_name, title, label) => {
  const puts = stubFetch(null, title)
  render(
    <LocaleProvider initialLocale={languageInfo.en.tag}>
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )
  fireEvent.click(await screen.findByRole('button', { name: 'Populate from app pages' }))
  await screen.findAllByDisplayValue('My Claims')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))
  const { items } = JSON.parse(String(puts[0].content)) as { items: { key: string; label: unknown }[] }
  expect(items.find((item) => item.key === 'home')?.label).toEqual(label)
})

test('Menu_edits_landing_page_and_omits_when_set_to_none', async () => {
  const puts = stubFetch(null)

  render(
    <LocaleProvider initialLocale={languageInfo.en.tag}>
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )

  // Empty state offers "Populate from app pages" template
  const templateBtn = await screen.findByRole('button', { name: 'Populate from app pages' })
  fireEvent.click(templateBtn)

  await waitFor(() => expect(screen.getAllByDisplayValue('Home Page').length).toBe(2))
  expect(screen.getAllByDisplayValue('My Claims').length).toBe(2)

  // Set second item ("home") as default landing page, then clear back to None
  const landingButtons = screen.getAllByRole('button', { name: 'Set as default landing page' })
  fireEvent.click(landingButtons[1])
  expect(screen.getByText('/runtime/pages/home')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'None' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  const saved = JSON.parse(String(puts[0].content)) as Record<string, unknown>
  expect('defaultLandingPage' in saved).toBe(false)
})

test('Menu_reorder_renumbers_order_and_preserves_unknown_target', async () => {
  const initial = {
    items: [
      { key: 'first', label: { ar: 'أول', en: 'First' }, kind: 'Page', target: 'missing-page', order: 1 },
      { key: 'second', label: { ar: 'ثانٍ', en: 'Second' }, kind: 'Page', target: 'home', order: 2 },
    ],
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale={languageInfo.en.tag}>
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )

  // Unknown target warning badge is shown and Arabic/English inputs keep independent dir/lang
  expect(await screen.findByText('Missing in app: missing-page')).toBeTruthy()
  const arInput = screen.getByDisplayValue('أول')
  const enInput = screen.getByDisplayValue('First')
  expect(arInput.getAttribute('dir')).toBe(languageInfo.ar.direction)
  expect(arInput.getAttribute('lang')).toBe(languageInfo.ar.tag)
  expect(enInput.getAttribute('dir')).toBe(languageInfo.en.direction)
  expect(enInput.getAttribute('lang')).toBe(languageInfo.en.tag)

  // Move item #2 up -> becomes #1, item #1 becomes #2
  fireEvent.click(screen.getByRole('button', { name: 'Move up #2' }))

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  expect(JSON.parse(String(puts[0].content))).toEqual({
    items: [
      { key: 'second', label: { ar: 'ثانٍ', en: 'Second' }, kind: 'Page', target: 'home', order: 1 },
      { key: 'first', label: { ar: 'أول', en: 'First' }, kind: 'Page', target: 'missing-page', order: 2 },
    ],
  })
})

test('Menu_shows_draft_saved_once_after_a_save_and_not_on_open', async () => {
  stubFetch(JSON.stringify({
    items: [{ key: 'home', label: { ar: 'الرئيسية', en: 'Home' }, kind: 'Page', target: 'home', order: 1 }],
  }))
  render(
    <LocaleProvider initialLocale="en">
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )

  await screen.findByDisplayValue('Home')
  expect(screen.queryByText('Draft saved.')).toBeNull()
  expect(screen.getByText('Draft r2')).toBeTruthy()

  fireEvent.change(screen.getByDisplayValue('Home'), { target: { value: 'Start' } })
  expect(screen.getByText('Draft differs from active Version').dataset.slot).toBe('badge')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  expect(await screen.findByText('Draft r3')).toBeTruthy()
  expect(screen.getAllByText('Draft saved.')).toHaveLength(1)
  const message = screen.getByText('Draft saved.')
  expect(message.getAttribute('role')).toBe('status')
  expect(message.getAttribute('aria-live')).toBe('polite')
  expect(screen.getByRole('button', { name: 'Save Draft' }).closest('.sticky')?.contains(message)).toBe(true)
  expect(screen.queryByText('Draft differs from active Version')).toBeNull()

  // The next change replaces the message with the badge.
  const button = screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement
  await waitFor(() => expect(button.disabled).toBe(false))
  fireEvent.change(screen.getByDisplayValue('Start'), { target: { value: 'Begin' } })
  expect(screen.getByText('Draft differs from active Version')).toBeTruthy()
  expect(screen.queryByText('Draft saved.')).toBeNull()
})

test('Menu_shows_the_badge_for_a_new_draft', async () => {
  stubFetch(null)
  render(
    <LocaleProvider initialLocale="en">
      <MenuEditor application="claims" definitionKey="main" />
    </LocaleProvider>,
  )

  await screen.findByRole('button', { name: 'Save Draft' })
  expect(screen.getByText('Not published yet').dataset.slot).toBe('badge')
  expect(screen.queryByText('Draft saved.')).toBeNull()
})
