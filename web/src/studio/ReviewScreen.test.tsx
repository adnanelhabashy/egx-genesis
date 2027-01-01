import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import type { Locale } from '../i18n/strings'
import ReviewScreen from './ReviewScreen'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const lang: Locale = 'en'

const definitions = [
  { kind: 'Form', key: 'case', active: '{"components":[]}', draft: '{"components":[{"key":"status","type":"textfield"}]}' },
  { kind: 'Workflow', key: 'approve', active: '{"expressions":{"amount":"1"}}', draft: '{"expressions":{"amount":"2"}}' },
]

const returns = [{
  kind: 'Form', key: 'case', note: 'Use a select for status.',
  returnedBy: '8f14e45f-ceea-467e-bd0e-6a1a3f2c9b10', returnedAt: '2026-12-11T09:30:00Z',
}]

function review(role = 'reviewer', extra: Record<string, unknown> = {}) {
  return json({ role, definitions, returns: [], submittedBy: null, submittedAt: null, ...extra })
}

test('Diff_covers_each_kind shows Form components and Workflow expressions', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => review('reviewer', { returns })))
  render(<ReviewScreen application="hr" lang={lang} />)
  expect(await screen.findByText('components.status')).toBeTruthy()
  expect(await screen.findByText('expressions.amount')).toBeTruthy()
  expect(screen.getByText(/Use a select for status./)).toBeTruthy()
})

test('Error_next_to_definition puts publish errors in the failing row', async () => {
  const send = vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/api/design/applications/hr/review') return review()
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/hr/publish' && options?.method === 'POST')
      return json({
        error: 'invalid_form', kind: 'Form', key: 'case',
        errors: ['component key "status" is not a field of Entity "Case"'],
      }, 400)
    throw new Error(`unexpected ${url}`)
  })
  vi.stubGlobal('fetch', send)

  render(<ReviewScreen application="hr" lang={lang} />)
  fireEvent.click(await screen.findByRole('button', { name: 'Publish' }))

  const formRow = await screen.findByRole('region', { name: 'Form · case' })
  expect(await within(formRow).findByText('component key "status" is not a field of Entity "Case"')).toBeTruthy()
  expect(within(formRow).getByText('components.status')).toBeTruthy()
  const workflowRow = screen.getByRole('region', { name: 'Workflow · approve' })
  expect(within(workflowRow).queryByText('component key "status" is not a field of Entity "Case"')).toBeNull()
  expect(within(workflowRow).getByText('expressions.amount')).toBeTruthy()
})

test('A refused Publish names a Definition that did not change, and so has no row', async () => {
  const live = '{"components":[{"key":"title","type":"textfield"}]}'
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    return url.endsWith('/review')
      ? review('reviewer', { definitions: [...definitions, { kind: 'Form', key: 'invoice', active: live, draft: live }] })
      : json({ error: 'invalid_form', kind: 'Form', key: 'invoice', errors: ['"title" is a Retired Field'] }, 400)
  }))
  render(<ReviewScreen application="hr" lang={lang} />)
  fireEvent.click(await screen.findByRole('button', { name: 'Publish' }))
  expect(await screen.findByText('Publish failed: Form · invoice: "title" is a Retired Field')).toBeTruthy()
})

test.each([
  ['en', 'Publish', 'The Storage Mode switch of Entity “Disclosure” has started'],
  ['ar', 'نشر', 'بدأ تحويل وضع التخزين للكيان «Disclosure»'],
] as const)('A started storage switch refuses Publish with a sentence in %s', async (locale, button, sentence) => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url.endsWith('/review'))
      return review('reviewer', { definitions: [{ kind: 'DataModel', key: 'Disclosure', draft: '{"fields":[{"name":"note"}]}', active: '{"fields":[]}' }] })
    return json({ error: 'storage_switch_started', kind: 'DataModel', key: 'Disclosure', errors: ['server text'] }, 400)
  }))
  render(<ReviewScreen application="hr" lang={locale} />)
  fireEvent.click(await screen.findByRole('button', { name: button }))
  const row = await screen.findByRole('region', { name: 'DataModel · Disclosure' })
  expect((await within(row).findByRole('alert')).textContent).toContain(sentence)
  expect(within(row).queryByText('server text')).toBeNull()
})

test.each([
  [{ error: 'invalid_data_model_change', errors: [{ field: 'lines.amount', rule: 'removed', message: 'lines.amount is not additive.' }] }, 'lines.amount is not additive.'],
  [{ error: 'invalid_page', errors: ['page: role "x" does not exist'] }, 'page: role "x" does not exist'],
  [{ error: 'invalid_permission', detail: 'field "lines" is unknown' }, 'field "lines" is unknown'],
])('A refused Publish that names no Definition still says why: %o', async (body, reason) => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    return url.endsWith('/review') ? review() : json(body, 400)
  }))
  render(<ReviewScreen application="hr" lang={lang} />)
  fireEvent.click(await screen.findByRole('button', { name: 'Publish' }))
  expect(await screen.findByText(`Publish failed: ${reason}`)).toBeTruthy()
})

test.each([
  ['en', 'Publish', 'Not published: the first step of Workflow “Approval” is not clear.'],
  ['ar', 'نشر', 'لم يتم النشر: الخطوة الأولى في سير العمل «Approval» غير واضحة.'],
] as const)('A Workflow with no clear first step is explained in %s', async (locale, button, sentence) => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    return url.endsWith('/review') ? review()
      : json({ error: 'workflow_start_step_unclear', workflow: 'Approval', errors: ['server text'] }, 400)
  }))
  render(<ReviewScreen application="hr" lang={locale} />)
  fireEvent.click(await screen.findByRole('button', { name: button }))
  expect(await screen.findByText((text) => text.includes(sentence))).toBeTruthy()
  expect(screen.queryByText(/server text/)).toBeNull()
})

// #527: a Workflow saved in Elsa Studio is listed under its name, and a list that may be incomplete says so.
test('A Workflow changed in Elsa Studio is listed by its name', async () => {
  const flow = (formKey: string) => JSON.stringify({ name: 'Approval', root: {
    activities: [{ id: 'a1', name: 'Approve', type: 'HumanTask', formKey }], connections: [] } })
  vi.stubGlobal('fetch', vi.fn(async () => review('reviewer', {
    definitions: [{ kind: 'Workflow', key: '3f2a', name: 'Approval', active: flow('old'), draft: flow('new') }] })))
  render(<ReviewScreen application="hr" lang={lang} />)
  const row = await screen.findByRole('region', { name: 'Workflow · Approval' })
  expect(within(row).getByText('activities.Approve.formKey')).toBeTruthy()
})

test.each([
  ['en', 'Publish', 'The Workflow changes could not be read from Elsa Studio'],
  ['ar', 'نشر', 'تعذّر قراءة تغييرات سير العمل من Elsa Studio'],
] as const)('Unread Workflow changes are a warning in %s, not "nothing changed"', async (locale, button, sentence) => {
  vi.stubGlobal('fetch', vi.fn(async () => review('reviewer', { definitions: [], workflowsUnavailable: true })))
  render(<ReviewScreen application="hr" lang={locale} />)
  expect(await screen.findByText((text) => text.includes(sentence))).toBeTruthy()
  expect(screen.queryByText(/No Definitions to review|لا توجد تعريفات للمراجعة/)).toBeNull()
  expect((screen.getByRole('button', { name: button }) as HTMLButtonElement).disabled).toBe(true)
})

test('Review_screen_is_keyboard_accessible', async () => {
  const send = vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/api/design/applications/hr/review') return review()
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/hr/review/return' && options?.method === 'POST')
      return new Response(null, { status: 204 })
    throw new Error(`unexpected ${url}`)
  })
  vi.stubGlobal('fetch', send)

  render(<ReviewScreen application="hr" lang={lang} />)
  const note = await screen.findByLabelText('Note for Form · case')
  const returnButtons = screen.getAllByRole('button', { name: 'Return to Creator' })
  const publish = screen.getByRole('button', { name: 'Publish' })

  // Diffs (plain text, first in the document), then each row's note and Return, then Publish.
  expect(note.compareDocumentPosition(returnButtons[0]) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  expect(returnButtons[returnButtons.length - 1].compareDocumentPosition(publish) & Node.DOCUMENT_POSITION_FOLLOWING)
    .toBeTruthy()
  expect(screen.getByText('components.status').compareDocumentPosition(note) & Node.DOCUMENT_POSITION_FOLLOWING)
    .toBeTruthy()
  expect(screen.getByRole('status').getAttribute('aria-live')).toBe('polite')

  fireEvent.change(note, { target: { value: 'Use a select.' } })
  fireEvent.click(returnButtons[0])
  await waitFor(() => expect(send).toHaveBeenCalledWith('/api/design/applications/hr/review/return', expect.objectContaining({
    method: 'POST',
    body: JSON.stringify({ kind: 'Form', key: 'case', note: 'Use a select.' }),
  })))
})

test('Creator_has_no_publish_button', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => review('creator')))
  render(<ReviewScreen application="hr" lang={lang} />)
  expect(await screen.findByText('components.status')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Publish' })).toBeNull()
  expect(screen.queryByRole('button', { name: 'Return to Creator' })).toBeNull()
  expect(screen.getByRole('button', { name: 'Submit for review' })).toBeTruthy()
})

test('Page_without_roles_warns_before_publish', async () => {
  const page = (roles: string[]) => JSON.stringify({ root: { component: 'page', props: {} }, components: {}, roles })
  vi.stubGlobal('fetch', vi.fn(async () => review('reviewer', { definitions: [
    { kind: 'Page', key: 'closed', active: null, draft: page([]) },
    { kind: 'Page', key: 'open', active: null, draft: page(['clerk']) },
  ] })))
  render(<ReviewScreen application="hr" lang={lang} />)
  const warning = 'No role is chosen. After Publish, nobody can open this Page.'
  expect(within(await screen.findByRole('region', { name: 'Page · closed' })).getByText(warning)).toBeTruthy()
  expect(within(screen.getByRole('region', { name: 'Page · open' })).queryByText(warning)).toBeNull()
})

// #338: the Reviewer approves code (ADR-0026), so the code itself is on the screen, as text.
test.each([
  ['en', 'Publish', 'Before', 'Now', 'Changed'],
  ['ar', 'نشر', 'قبل', 'الآن', 'معدّل'],
] as const)('A changed Workflow expression shows its code before and now in %s', async (locale, button, before, now, changed) => {
  const flow = (value: string) => JSON.stringify({ root: { id: 'r', activities: [
    { id: 'a1', type: 'HumanTask', name: 'Approve', amount: { expression: { type: 'JavaScript', value } } }], connections: [] } })
  vi.stubGlobal('fetch', vi.fn(async () => json({ role: 'reviewer', returns: [], submittedBy: null, submittedAt: null,
    definitions: [{ kind: 'Workflow', key: '3f2a', name: 'Approval', active: flow('x > 1'), draft: flow('<img src=x>\u202E') }] })))
  render(<ReviewScreen application="hr" lang={locale} />)
  const row = await screen.findByRole('region', { name: 'Workflow · Approval' })
  expect(await screen.findByRole('button', { name: button })).toBeTruthy()
  for (const word of [before, now, changed, 'JavaScript']) expect(within(row).getByText(word)).toBeTruthy()
  expect([...row.querySelectorAll('pre')].map((code) => [code.textContent, code.dir]))
    .toEqual([['x > 1', 'ltr'], ['<img src=x>⟨U+202E⟩', 'ltr']])
  expect(row.querySelector('img')).toBeNull()
})
