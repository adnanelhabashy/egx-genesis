import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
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
