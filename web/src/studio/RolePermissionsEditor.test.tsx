import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { RolePermissionsEditor } from './RolePermissionsEditor'

// Radix Select needs these browser APIs, which jsdom lacks.
Element.prototype.hasPointerCapture ??= () => false
Element.prototype.releasePointerCapture ??= () => {}
Element.prototype.scrollIntoView ??= () => {}

/** Opens the app's dropdown by its accessible name and picks an option by its label. */
function pickChoice(name: string, option: string) {
  fireEvent.keyDown(screen.getByRole('combobox', { name }), { key: 'Enter' })
  fireEvent.click(screen.getByRole('option', { name: option }))
}

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const appDefinitions = [
  { kind: 'DataModel', key: 'Disclosure', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'Workflow', key: 'ApprovalFlow', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'Endpoint', key: 'ExportCsv', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'RolePermissions', key: 'applicant', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'RolePermissions', key: 'reviewer', draftRevision: 1, activeVersion: 1, differsFromActive: false },
]

function stubFetch(draftContent: string | null, extraFields: unknown[] = []) {
  const puts: Record<string, unknown>[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: appDefinitions })
    if (url === '/api/design/applications/claims/definitions/DataModel/Disclosure') {
      return json({
        content: JSON.stringify({
          fields: [
            { name: 'title', type: 'string', required: true },
            { name: 'examinerNotes', type: 'string', required: false },
            ...extraFields,
          ],
        }),
        revision: 1,
        canEdit: true,
      })
    }
    if (url === '/api/design/applications/claims/definitions/RolePermissions/applicant') {
      return json({
        content: JSON.stringify({
          permissions: [
            { action: 'read', entity: 'Disclosure' },
            { action: 'create', entity: 'Disclosure' },
            { action: 'start', entity: 'Workflow', field: 'ApprovalFlow' },
          ],
        }),
        revision: 1,
        canEdit: true,
      })
    }
    if (url === '/api/design/applications/claims/definitions/RolePermissions/reviewer/active') {
      return json({}, 404)
    }
    if (url === '/api/design/applications/claims/definitions/RolePermissions/reviewer') {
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

test('RolePermissions_loads_draft_and_resaves_equivalent_json', async () => {
  const initial = {
    permissions: [
      { action: 'read', entity: 'Disclosure' },
      { action: 'write', entity: 'Disclosure', field: 'examinerNotes' },
      { action: 'view', entity: 'Form' },
      { action: 'reassign', entity: 'HumanTask' },
    ],
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  const readChip = await screen.findByRole('button', { name: 'Disclosure Read' })
  expect(readChip.getAttribute('aria-pressed')).toBe('true')
  expect(screen.getByRole('button', { name: 'Disclosure Create' }).getAttribute('aria-pressed')).toBe('false')
  expect(screen.getByRole('button', { name: 'HumanTask reassign' }).getAttribute('aria-pressed')).toBe('true')

  // Plain-language summary lists granted permissions
  expect(await screen.findByText(/Disclosure: Read · examinerNotes \(Write\)/)).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  expect(JSON.parse(String(puts[0].content))).toEqual(initial)
})

test('RolePermissions_toggling_chips_and_presets_updates_json', async () => {
  const puts = stubFetch(JSON.stringify({ permissions: [] }))

  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  const disclosureRead = await screen.findByRole('button', { name: 'Disclosure Read' })
  fireEvent.click(disclosureRead)
  fireEvent.click(screen.getByRole('button', { name: 'ApprovalFlow Start' }))
  fireEvent.click(screen.getByRole('button', { name: 'ExportCsv Invoke' }))

  // Expand Disclosure fields and grant title Read + Write
  fireEvent.click(screen.getByRole('button', { name: /Disclosure\s*Fields \(2\)/ }))
  fireEvent.click(await screen.findByRole('button', { name: 'Disclosure.title Read' }))
  fireEvent.click(screen.getByRole('button', { name: 'Disclosure.title Write' }))

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  expect(JSON.parse(String(puts[0].content))).toEqual({
    permissions: [
      { action: 'read', entity: 'Disclosure' },
      { action: 'start', entity: 'Workflow', field: 'ApprovalFlow' },
      { action: 'invoke', entity: 'ExportCsv' },
      { action: 'read', entity: 'Disclosure', field: 'title' },
      { action: 'write', entity: 'Disclosure', field: 'title' },
    ],
  })

  // Apply Read only preset -> updates chips without auto-saving
  fireEvent.click(screen.getByRole('button', { name: 'Read only' }))
  expect(puts).toHaveLength(1)
  expect(screen.getByRole('button', { name: 'Disclosure.title Write' }).getAttribute('aria-pressed')).toBe('false')
  expect(screen.getByRole('button', { name: 'Form view' }).getAttribute('aria-pressed')).toBe('true')
})

test('RolePermissions_preserves_unknown_entities_and_fields_and_copy_from_role', async () => {
  const initial = {
    permissions: [
      { action: 'read', entity: 'Disclosure' },
      { action: 'read', entity: 'ArchivedEntity' },
      { action: 'write', entity: 'Disclosure', field: 'removedField' },
    ],
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  expect(await screen.findByText('read · ArchivedEntity')).toBeTruthy()
  expect(screen.getByText('write · Disclosure.removedField')).toBeTruthy()
  expect(screen.getAllByText('Unknown in app').length).toBe(2)

  // Preset preserves unknown flagged rows while updating known permissions
  fireEvent.click(screen.getByRole('button', { name: 'Reviewer' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  const saved = JSON.parse(String(puts[0].content)) as { permissions: { action: string; entity: string; field?: string }[] }
  expect(saved.permissions).toContainEqual({ action: 'read', entity: 'ArchivedEntity' })
  expect(saved.permissions).toContainEqual({ action: 'write', entity: 'Disclosure', field: 'removedField' })
  expect(saved.permissions).toContainEqual({ action: 'reassign', entity: 'HumanTask' })

  // Copy from another role loads applicant permissions without auto-saving
  pickChoice('Copy from another role', 'applicant')
  await waitFor(() =>
    expect(screen.getByRole('button', { name: 'Disclosure Create' }).getAttribute('aria-pressed')).toBe('true'))
  expect(puts).toHaveLength(1)
})

test('RolePermissions_partner_role_flag_round_trips', async () => {
  const puts = stubFetch(JSON.stringify({ permissions: [], partnerRole: true }))

  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  const toggle = await screen.findByRole('button', { name: 'Partner Role' })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))
  expect(JSON.parse(String(puts[0].content))).toEqual({ permissions: [], partnerRole: true })
})

test('RolePermissions_hidden_chip_removes_field_read_and_write', async () => {
  const puts = stubFetch(JSON.stringify({
    permissions: [
      { action: 'read', entity: 'Disclosure', field: 'title' },
      { action: 'write', entity: 'Disclosure', field: 'title' },
      { action: 'read', entity: 'Disclosure', field: 'examinerNotes' },
    ],
  }))

  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: /Disclosure\s*Fields \(2\)/ }))
  expect((await screen.findByRole('button', { name: 'Disclosure.title Hidden' })).getAttribute('aria-pressed')).toBe('false')
  fireEvent.click(screen.getByRole('button', { name: 'Disclosure.title Hidden' }))
  expect(screen.getByRole('button', { name: 'Disclosure.title Hidden' }).getAttribute('aria-pressed')).toBe('true')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))
  expect(JSON.parse(String(puts[0].content))).toEqual({
    permissions: [{ action: 'read', entity: 'Disclosure', field: 'examinerNotes' }],
  })
})

test('RolePermissions_shows_draft_saved_once_after_a_save_and_not_on_open', async () => {
  stubFetch(JSON.stringify({ permissions: [] }))
  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  await screen.findByRole('button', { name: 'Disclosure Read' })
  expect(screen.queryByText('Draft saved.')).toBeNull()
  expect(screen.getByText('Draft r2')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Disclosure Read' }))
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
  fireEvent.click(screen.getByRole('button', { name: 'Disclosure Read' }))
  expect(screen.getByText('Draft differs from active Version')).toBeTruthy()
  expect(screen.queryByText('Draft saved.')).toBeNull()
})

test('RolePermissions_shows_the_badge_for_a_new_draft', async () => {
  stubFetch(null)
  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  await screen.findByRole('button', { name: 'Save Draft' })
  expect(screen.getByText('Not published yet').dataset.slot).toBe('badge')
  expect(screen.queryByText('Draft saved.')).toBeNull()
})

test('RolePermissions_shows_the_message_in_the_save_bar_after_a_discard', async () => {
  stubFetch(JSON.stringify({ permissions: [{ action: 'read', entity: 'Disclosure' }] }))
  const stubbed = fetch
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) =>
    String(input).endsWith('/RolePermissions/reviewer/active')
      ? json({ content: JSON.stringify({ permissions: [] }) })
      : stubbed(input, options)))
  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: /^Discard/ }))
  const message = await screen.findByText('Draft saved.')
  expect(screen.getByRole('button', { name: 'Save Draft' }).closest('.sticky')?.contains(message)).toBe(true)
  expect(screen.getByRole('button', { name: 'Disclosure Read' }).getAttribute('aria-pressed')).toBe('false')
})

test('RolePermissions_grants_detail_rows_sub_fields', async () => {
  const puts = stubFetch(JSON.stringify({ permissions: [] }), [
    { name: 'lines', type: 'list', required: false, fields: [{ name: 'amount', type: 'decimal', required: true }] },
  ])
  render(
    <LocaleProvider initialLocale="en">
      <RolePermissionsEditor application="claims" definitionKey="reviewer" />
    </LocaleProvider>,
  )
  fireEvent.click(await screen.findByRole('button', { name: /Disclosure\s*Fields \(4\)/ }))
  fireEvent.click(await screen.findByRole('button', { name: 'Disclosure.lines.amount Write' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))
  expect(JSON.parse(String(puts[0].content)).permissions)
    .toContainEqual({ action: 'write', entity: 'Disclosure', field: 'lines.amount' })
})
