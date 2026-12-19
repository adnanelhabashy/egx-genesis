import { useState } from 'react'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import JsonDefinitionEditor from './JsonDefinitionEditor'
import { LookupEditor, type LookupInputDraft } from './LookupEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  document.documentElement.dir = ''
  document.documentElement.lang = ''
})

function respond(status: number, body: unknown): Response {
  return { ok: status >= 200 && status < 300, status, json: async () => body } as Response
}

function Harness({ initial, fields, onChange }: {
  initial: LookupInputDraft[]
  fields: ReadonlyArray<{ key: string; type: string }>
  onChange: (inputs: LookupInputDraft[]) => void
}) {
  const [inputs, setInputs] = useState(initial)
  return (
    <LookupEditor inputs={inputs} fields={fields} onChange={(next) => {
      setInputs(next)
      onChange(next)
    }} />
  )
}

test('Lookup_mapping_editor', () => {
  const onChange = vi.fn()
  render(
    <LocaleProvider initialLocale="en">
      <Harness
        initial={[{ name: 'sector', from: 'field', source: 'sector', type: 'string' }]}
        fields={[{ key: 'sector', type: 'textfield' }, { key: 'branch', type: 'textfield' }]}
        onChange={onChange}
      />
    </LocaleProvider>,
  )

  expect((screen.getByLabelText('Input name 1') as HTMLInputElement).value).toBe('sector')
  expect((screen.getByLabelText('From 1') as HTMLSelectElement).value).toBe('field')
  expect((screen.getByLabelText('Source 1') as HTMLSelectElement).value).toBe('sector')
  expect(screen.queryByLabelText(/expression/i)).toBeNull()

  fireEvent.change(screen.getByLabelText('Input name 1'), { target: { value: 'division' } })
  fireEvent.change(screen.getByLabelText('Source 1'), { target: { value: 'branch' } })
  expect(onChange).toHaveBeenLastCalledWith([
    { name: 'division', from: 'field', source: 'branch', type: 'string' },
  ])

  fireEvent.change(screen.getByLabelText('From 1'), { target: { value: 'constant' } })
  expect(onChange).toHaveBeenLastCalledWith([
    { name: 'division', from: 'constant', source: '', type: 'string' },
  ])
  fireEvent.change(screen.getByLabelText('Constant value 1'), { target: { value: 'banking' } })
  expect(onChange).toHaveBeenLastCalledWith([
    { name: 'division', from: 'constant', source: 'banking', type: 'string' },
  ])

  fireEvent.click(screen.getByRole('button', { name: 'Add input' }))
  fireEvent.change(screen.getByLabelText('Input name 2'), { target: { value: 'region' } })
  fireEvent.change(screen.getByLabelText('Source 2'), { target: { value: 'branch' } })
  fireEvent.change(screen.getByLabelText('Type 2'), { target: { value: 'number' } })
  expect(onChange).toHaveBeenLastCalledWith([
    { name: 'division', from: 'constant', source: 'banking', type: 'string' },
    { name: 'region', from: 'field', source: 'branch', type: 'number' },
  ])

  fireEvent.click(screen.getByRole('button', { name: 'Remove input 1' }))
  expect(onChange).toHaveBeenLastCalledWith([
    { name: 'region', from: 'field', source: 'branch', type: 'number' },
  ])
})

test('Lookup_definition_editor_saves_mapping', async () => {
  const content = JSON.stringify({
    operationKey: 'company-op', entity: 'Company', valueColumn: 'value',
    labelAr: 'nameAr', labelEn: 'nameEn', external: false, cacheSeconds: 60, inputs: [],
  })
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url === '/api/design/applications/hr/definitions') {
      return respond(200, { definitions: [{ kind: 'Form', key: 'disclosure', draftRevision: 1 }] })
    }
    if (url === '/api/design/applications/hr/definitions/Form/disclosure') {
      return respond(200, {
        content: JSON.stringify({
          display: 'form',
          components: [
            { type: 'textfield', key: 'sector' },
            { type: 'select', key: 'company', dataSrc: 'values', lookup: 'company' },
          ],
        }),
        revision: 1,
        canEdit: true,
      })
    }
    if (url.endsWith('/definitions/Lookup/company/active')) return respond(404, { error: 'no_active_version' })
    if (url === '/api/design/applications/hr/definitions/Lookup/company' && options?.method === 'PUT') {
      return respond(200, { revision: 3 })
    }
    if (url === '/api/design/applications/hr/definitions/Lookup/company') {
      return respond(200, { content, revision: 2, canEdit: true })
    }
    return respond(404, { error: 'not_found' })
  })
  vi.stubGlobal('fetch', send)

  render(
    <LocaleProvider initialLocale="en">
      <JsonDefinitionEditor application="hr" kind="Lookup" definitionKey="company" />
    </LocaleProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'Add input' }))
  fireEvent.change(screen.getByLabelText('Input name 1'), { target: { value: 'sector' } })
  await waitFor(() => expect(
    screen.getByLabelText('Source 1').querySelector('option[value="sector"]')).not.toBeNull())
  fireEvent.change(screen.getByLabelText('Source 1'), { target: { value: 'sector' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

  await waitFor(() => expect(send).toHaveBeenCalledWith(
    '/api/design/applications/hr/definitions/Lookup/company',
    expect.objectContaining({ method: 'PUT' }),
  ))
  const put = send.mock.calls.find(([url, options]) =>
    url === '/api/design/applications/hr/definitions/Lookup/company'
    && (options as RequestInit | undefined)?.method === 'PUT')!
  const saved = JSON.parse(String((put[1] as RequestInit).body))
  expect(saved.expectedRevision).toBe(2)
  expect(JSON.parse(saved.content).inputs).toEqual([
    { name: 'sector', from: 'field', source: 'sector', type: 'string' },
  ])
})
