import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import DataModelDesigner from './DataModelDesigner'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

function respond(status: number, body: unknown): Response {
  return { ok: status >= 200 && status < 300, status, json: async () => body } as Response
}

function addField(name: string, type: string) {
  fireEvent.click(screen.getByRole('button', { name: 'Add field' }))
  fireEvent.change(screen.getAllByLabelText(/^Field \d+ name$/).at(-1)!, { target: { value: name } })
  fireEvent.change(screen.getAllByLabelText(/^Field \d+ type$/).at(-1)!, { target: { value: type } })
}

async function waitForSave(): Promise<HTMLButtonElement> {
  let button: HTMLButtonElement | undefined
  await waitFor(() => {
    button = screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement
    expect(button.disabled).toBe(false)
  })
  return button!
}

test('Designer_saves_four_fields', async () => {
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  for (const [name, type] of [['amount', 'number'], ['reason', 'string'], ['examinerNotes', 'string'], ['urgent', 'boolean']] as const) {
    addField(name, type)
  }
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith('/api/design/applications/hr/definitions/DataModel/Disclosure', expect.objectContaining({ method: 'PUT' })))
  const body = JSON.parse(String(send.mock.calls.at(-1)![1]!.body))
  expect(JSON.parse(body.content).fields.map((f: { name: string }) => f.name)).toEqual(['amount', 'reason', 'examinerNotes', 'urgent'])
  expect(JSON.parse(body.content).fields.map((f: { type: string }) => f.type)).toEqual(['number', 'string', 'string', 'boolean'])
})

test('Designer_offers_and_saves_an_attachment_field', async () => {
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Request" />)
  await waitForSave()
  addField('quotation', 'attachment')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith('/api/design/applications/hr/definitions/DataModel/Request', expect.objectContaining({ method: 'PUT' })))
  const body = JSON.parse(String(send.mock.calls.at(-1)![1]!.body))
  expect(JSON.parse(body.content).fields).toEqual([expect.objectContaining({ name: 'quotation', type: 'attachment' })])
})

test('Designer_creates_and_edits_a_detail_list', async () => {
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="erp" entity="Invoice" />)
  await waitForSave()
  addField('lines', 'list')
  fireEvent.change(screen.getByLabelText('Field 1 min rows'), { target: { value: '1' } })
  fireEvent.change(screen.getByLabelText('Field 1 max rows'), { target: { value: '50' } })

  fireEvent.click(screen.getByRole('button', { name: 'Add sub-field' }))
  fireEvent.change(screen.getByLabelText('Sub-field 1 name'), { target: { value: 'amount' } })
  fireEvent.change(screen.getByLabelText('Sub-field 1 type'), { target: { value: 'decimal' } })
  fireEvent.click(screen.getByLabelText('Sub-field 1 required'))
  fireEvent.change(screen.getByLabelText('Sub-field 1 precision'), { target: { value: '12' } })
  fireEvent.change(screen.getByLabelText('Sub-field 1 scale'), { target: { value: '2' } })

  fireEvent.click(screen.getByRole('button', { name: 'Add sub-field' }))
  fireEvent.change(screen.getByLabelText('Sub-field 2 name'), { target: { value: 'note' } })

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({ method: 'PUT' })))
  const saved = JSON.parse(JSON.parse(String(send.mock.calls.at(-1)![1]!.body)).content).fields
  expect(saved).toEqual([{
    name: 'lines', type: 'list', required: false, minRows: 1, maxRows: 50,
    fields: [
      { name: 'amount', type: 'decimal', required: true, precision: 12, scale: 2 },
      { name: 'note', type: 'string', required: false },
    ],
  }])

  fireEvent.click(screen.getByRole('button', { name: 'Remove sub-field 2' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(send.mock.calls.filter(([, options]) => options?.method === 'PUT')).toHaveLength(2))
  const afterRemove = JSON.parse(JSON.parse(String(send.mock.calls.at(-1)![1]!.body)).content).fields
  expect(afterRemove[0].fields).toHaveLength(1)
})

test('Detail_list_loads_existing_rows_and_marks_nested_server_errors', async () => {
  const content = JSON.stringify({
    fields: [{
      name: 'lines', type: 'list', required: true, maxRows: 10,
      fields: [{ name: 'sku', type: 'string', required: true, maxLength: 20 }],
    }],
  })
  const send = vi.fn(async (url: string, options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : options?.method === 'PUT'
        ? respond(400, {
            errors: {
              'fields[0].fields[0].maxLength': ['Field "sku": "maxLength" must be a whole number.'],
            },
          })
        : respond(200, { content, revision: 1, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="erp" entity="Invoice" />)
  await waitForSave()
  expect((screen.getByLabelText('Field 1 max rows') as HTMLInputElement).value).toBe('10')
  expect((screen.getByLabelText('Sub-field 1 name') as HTMLInputElement).value).toBe('sku')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  const maxLength = screen.getByLabelText('Sub-field 1 maxLength')
  await waitFor(() => expect(maxLength.getAttribute('aria-invalid')).toBe('true'))
  expect(document.getElementById(maxLength.getAttribute('aria-describedby')!)?.textContent)
    .toContain('Field "sku": "maxLength" must be a whole number.')
})

test('Detail_list_editor_is_keyboard_accessible_in_Arabic_RTL', async () => {
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(
    <LocaleProvider initialLocale="ar">
      <DataModelDesigner application="erp" entity="Invoice" />
    </LocaleProvider>,
  )
  await screen.findByRole('button', { name: 'حفظ المسودة' })
  expect(document.documentElement.dir).toBe('rtl')

  fireEvent.click(screen.getByRole('button', { name: 'إضافة حقل' }))
  fireEvent.change(screen.getByLabelText(/الحقل 1 النوع/), { target: { value: 'list' } })
  const maxRows = screen.getByLabelText(/الحد الأقصى للصفوف/)
  maxRows.focus()
  expect(document.activeElement).toBe(maxRows)
  fireEvent.change(maxRows, { target: { value: '25' } })

  const addSub = screen.getByRole('button', { name: 'إضافة حقل فرعي' })
  addSub.focus()
  fireEvent.click(addSub)
  expect(screen.getByLabelText(/الحقل الفرعي 1 الاسم/)).toBeTruthy()
})

test('Designer_saves_managed_mode', async () => {
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  fireEvent.change(screen.getByLabelText('Storage Mode'), { target: { value: 'managed' } })
  addField('amount', 'number')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(
    '/api/design/applications/hr/definitions/DataModel/Disclosure',
    expect.objectContaining({ method: 'PUT' })))
  const body = JSON.parse(String(send.mock.calls.at(-1)![1]!.body))
  expect(JSON.parse(body.content).storage).toBe('managed')
  expect(JSON.parse(body.content).fields[0].name).toBe('amount')
})

test('Stale_save_shows_conflict', async () => {
  const content = JSON.stringify({ fields: [{ name: 'amount', type: 'number', required: true }] })
  const send = vi.fn(async (url: string, options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : options?.method === 'PUT'
        ? respond(409, { error: 'stale_revision', currentRevision: 3 })
        : respond(200, { content, revision: 1, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(screen.getByRole('status').textContent)
    .toContain('Someone else saved this Data Model. Reload before saving.'))
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('amount')
})

test('Server_error_marks_row', async () => {
  const send = vi.fn(async (url: string, options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : options?.method === 'PUT'
        ? respond(400, {
            status: 400,
            title: 'One or more validation errors occurred.',
            errors: {
              content: ['A Data Model is an object with a "fields" array.'],
              'fields[2].minLength': ['Field "examinerNotes": "minLength" must be a whole number.'],
            },
          })
        : respond(200, { content: null, revision: 0, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  addField('amount', 'number')
  addField('reason', 'string')
  addField('examinerNotes', 'string')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

  const minLength = screen.getByLabelText('Field 3 minLength')
  await waitFor(() => expect(minLength.getAttribute('aria-invalid')).toBe('true'))
  const describedBy = minLength.getAttribute('aria-describedby')
  expect(describedBy).toBeTruthy()
  expect(document.getElementById(describedBy!)?.textContent)
    .toContain('Field "examinerNotes": "minLength" must be a whole number.')
  expect(minLength.closest('tr')?.getAttribute('data-invalid')).toBe('true')
  expect(screen.getByRole('alert').textContent)
    .toContain('A Data Model is an object with a "fields" array.')
  // Every other row and value survives the rejection.
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('amount')
  expect((screen.getByLabelText('Field 2 name') as HTMLInputElement).value).toBe('reason')
  expect((screen.getByLabelText('Field 3 name') as HTMLInputElement).value).toBe('examinerNotes')
})

test('Reviewer_read_only', async () => {
  const content = JSON.stringify({ fields: [{ name: 'amount', type: 'number', required: true }] })
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content, revision: 2, canEdit: false }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitFor(() => expect(screen.getByText('Read-only: a Reviewer cannot save.')).toBeTruthy())
  expect(screen.queryByRole('button', { name: 'Save Draft' })).toBeNull()
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('amount')
})

test('Save_keeps_date_decimal_and_hidden_properties', async () => {
  // Checkpoint 3 A4: a Draft with date and decimal fields must not turn them into strings.
  const fields = [
    { name: 'incidentDate', type: 'date' },
    { name: 'amount', type: 'decimal', precision: 18, scale: 2 },
    { name: 'email', type: 'string', format: 'email' },
  ]
  const send = vi.fn(async (url: string, _options?: RequestInit) =>
    url === '/bff/csrf'
      ? respond(200, { token: 't' })
      : respond(200, { content: JSON.stringify({ fields }), revision: 1, canEdit: true }))
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  fireEvent.click(await waitForSave())
  await waitFor(() => expect(send).toHaveBeenCalledWith(expect.any(String), expect.objectContaining({ method: 'PUT' })))
  const saved = JSON.parse(JSON.parse(String(send.mock.calls.at(-1)![1]!.body)).content).fields
  expect(saved).toEqual(fields.map((field) => ({ required: false, ...field })))
})

test('Discard_restores_the_active_version', async () => {
  const draft = JSON.stringify({ fields: [{ name: 'changed', type: 'string' }] })
  const active = JSON.stringify({ fields: [{ name: 'original', type: 'date' }] })
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url.endsWith('/active')) return respond(200, { content: active, version: 1 })
    if (options?.method === 'PUT') return respond(200, { revision: 3 })
    return respond(200, { content: draft, revision: 2, canEdit: true })
  })
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitFor(() => expect((screen.getByRole('button', { name: 'Discard' }) as HTMLButtonElement).disabled).toBe(false))
  fireEvent.click(screen.getByRole('button', { name: 'Discard' }))
  fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }))
  await waitFor(() => expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('original'))
  const put = send.mock.calls.find(([, options]) => options?.method === 'PUT')!
  expect(JSON.parse(String(put[1]!.body))).toEqual({ content: active, expectedRevision: 2 })
})

test('Delete_draft_shown_without_active_version_and_confirms_delete', async () => {
  const draft = JSON.stringify({ fields: [{ name: 'amount', type: 'number', required: true }] })
  const onDeleted = vi.fn()
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    if (options?.method === 'DELETE') return { ok: true, status: 204, json: async () => undefined } as Response
    return respond(200, { content: draft, revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" onDeleted={onDeleted} />)

  const deleteButton = await screen.findByRole('button', { name: 'Delete draft' }) as HTMLButtonElement
  expect(deleteButton.disabled).toBe(false)
  expect(deleteButton.getAttribute('data-variant')).toBe('destructive')
  expect(deleteButton.querySelector('svg')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull()

  fireEvent.click(deleteButton)
  expect(screen.getByRole('dialog')).toBeTruthy()
  expect(screen.getByText('Delete draft?')).toBeTruthy()
  expect(screen.getByText(/This removes the Draft; nothing was published\./)).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(
    '/api/design/applications/hr/definitions/DataModel/Disclosure',
    expect.objectContaining({
      method: 'DELETE',
      headers: { 'X-CSRF-Token': 't' },
    }),
  ))
  await waitFor(() => expect(onDeleted).toHaveBeenCalledTimes(1))
})

test('Delete_draft_cancel_and_escape_return_focus_without_deleting', async () => {
  const draft = JSON.stringify({ fields: [{ name: 'amount', type: 'number', required: true }] })
  const send = vi.fn(async (url: string) => {
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    return respond(200, { content: draft, revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)

  const deleteButton = await screen.findByRole('button', { name: 'Delete draft' })
  fireEvent.click(deleteButton)
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(deleteButton)

  fireEvent.click(deleteButton)
  const dialog = screen.getByRole('dialog')
  fireEvent.keyDown(dialog, { key: 'Escape' })
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(deleteButton)
  expect(send.mock.calls.some((call) => ((call as unknown[])[1] as RequestInit | undefined)?.method === 'DELETE')).toBe(false)
})

test('Delete_draft_404_and_other_error_keep_editor', async () => {
  const draft = JSON.stringify({ fields: [{ name: 'amount', type: 'number', required: true }] })
  let nextStatus = 404
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    if (options?.method === 'DELETE') {
      return nextStatus === 404
        ? respond(404, { error: 'no_draft' })
        : respond(500, { error: 'server_error' })
    }
    return respond(200, { content: draft, revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)

  fireEvent.click(await screen.findByRole('button', { name: 'Delete draft' }))
  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('No Draft exists to delete.'))
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('amount')

  nextStatus = 500
  fireEvent.click(screen.getByRole('button', { name: 'Delete draft' }))
  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Could not delete the Draft (500)'))
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).value).toBe('amount')
})

// #539: a published field is renamed by retiring it and adding a field that copies its data.
function publishedModel(fields: unknown[], draft: unknown[] = fields) {
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (options?.method === 'PUT') return respond(200, { revision: 2 })
    return url.endsWith('/active')
      ? respond(200, { content: JSON.stringify({ fields }) })
      : respond(200, { content: JSON.stringify({ fields: draft }), revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)
  return async () => {
    fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
    const put = () => send.mock.calls.filter(([, options]) => options?.method === 'PUT').at(-1)
    await waitFor(() => expect(put()).toBeTruthy())
    return JSON.parse(JSON.parse(String(put()![1]!.body)).content).fields
  }
}

test('Rename_retires_the_field_and_copies_it_to_an_optional_one', async () => {
  const save = publishedModel([
    { name: 'reason', type: 'string', required: true, maxLength: 200, format: 'email', default: 'x' },
    { name: 'amount', type: 'number', required: false },
  ])
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  // Typing over a published name would remove the field, which Publish refuses.
  expect((screen.getByLabelText('Field 1 name') as HTMLInputElement).readOnly).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Rename field reason' }))
  const name = screen.getByLabelText('Field 1 name') as HTMLInputElement
  expect(name.value).toBe('')
  expect(document.activeElement).toBe(name)
  expect(screen.getByRole('region', { name: 'Retired fields' }).textContent).toContain('reason')
  expect(screen.getByText('Copies the data of "reason" at Publish. Starts optional.')).toBeTruthy()
  fireEvent.change(name, { target: { value: 'motive' } })
  expect((screen.getByLabelText('Field 2 name') as HTMLInputElement).value).toBe('amount')

  expect(await save()).toEqual([
    { name: 'reason', type: 'string', required: true, maxLength: 200, format: 'email', default: 'x', retired: true },
    { name: 'motive', type: 'string', required: false, maxLength: 200, format: 'email', copyFrom: 'reason' },
    { name: 'amount', type: 'number', required: false },
  ])
})

test('Restore_undoes_an_unpublished_rename', async () => {
  const fields = [{ name: 'reason', type: 'string', required: true }]
  const save = publishedModel(fields)
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  fireEvent.click(screen.getByRole('button', { name: 'Rename field reason' }))
  fireEvent.click(screen.getByRole('button', { name: 'Restore field reason' }))
  expect(screen.queryByRole('region', { name: 'Retired fields' })).toBeNull()
  expect(await save()).toEqual(fields)
})

test('Changing_a_renamed_fields_type_keeps_the_copy_only_when_the_server_can_copy', async () => {
  const save = publishedModel([{ name: 'amount', type: 'string', required: false }])
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  fireEvent.click(screen.getByRole('button', { name: 'Rename field amount' }))
  fireEvent.change(screen.getByLabelText('Field 1 name'), { target: { value: 'total' } })
  fireEvent.change(screen.getByLabelText('Field 1 type'), { target: { value: 'number' } })
  expect((await save())[1]).toEqual({ name: 'total', type: 'number', required: false, copyFrom: 'amount' })
  fireEvent.change(screen.getByLabelText('Field 1 type'), { target: { value: 'list' } })
  expect(screen.queryByText(/Copies the data of/)).toBeNull()
})

test('Only_copyable_published_fields_can_be_renamed_and_a_published_retire_stays', async () => {
  const save = publishedModel([
    { name: 'title', type: 'localisedText', required: false },
    { name: 'lines', type: 'list', required: false, fields: [] },
    { name: 'old', type: 'string', required: false, retired: true },
  ])
  render(<DataModelDesigner application="hr" entity="Disclosure" />)
  await waitForSave()
  expect(screen.queryByRole('button', { name: /^Rename field/ })).toBeNull()
  expect(screen.queryByRole('button', { name: 'Restore field old' })).toBeNull()
  // A field that is not published yet is simply edited.
  addField('fresh', 'string')
  expect(screen.queryByRole('button', { name: 'Retire field fresh' })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Retire field title' }))
  expect((await save()).map((field: { name: string; retired?: boolean }) => [field.name, field.retired]))
    .toEqual([['title', true], ['lines', undefined], ['old', true], ['fresh', undefined]])
})

test('The_list_shows_the_Applications_Data_Models', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.endsWith('/definitions')
    ? respond(200, { definitions: [{ kind: 'DataModel', key: 'Invoice' }, { kind: 'Form', key: 'main' }, { kind: 'DataModel', key: 'Customer' }] })
    : respond(200, { content: null, revision: 0, canEdit: true })))
  render(<LocaleProvider initialLocale="en"><DataModelDesigner application="erp" entity="Invoice" /></LocaleProvider>)
  const list = within(screen.getByRole('navigation', { name: 'Data Models' }))
  await waitFor(() => expect(list.getAllByRole('button').map((button) => button.textContent)).toEqual(['Customer', 'Invoice']))
  expect(screen.queryByText('No Data Models yet.')).toBeNull()
})

test('An_Application_without_Data_Models_says_so', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.endsWith('/definitions')
    ? respond(200, { definitions: [] }) : respond(404, {})))
  render(<LocaleProvider initialLocale="en"><DataModelDesigner application="erp" entity="Invoice" /></LocaleProvider>)
  expect(await screen.findByText('No Data Models yet.')).toBeTruthy()
})
