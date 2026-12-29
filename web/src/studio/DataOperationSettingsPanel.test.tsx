import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { DataOperationSettingsPanel, type DataOperation } from './DataOperationSettingsPanel'

afterEach(cleanup)

const definition: DataOperation = {
  dataSource: 'orders-read',
  kind: 'sql',
  sql: 'select id from orders where status = :status limit 20',
  inputs: [{ name: 'status', type: 'string' }],
  outputs: [{ name: 'id', type: 'string', column: 'id' }],
  readOnly: true,
  idempotent: true,
  timeoutSeconds: 30,
  maxRows: 100,
}

const sources = [
  { key: 'orders-read', mode: 'test' as const, writable: false },
  { key: 'orders-write', mode: 'production' as const, writable: true },
]

function renderPanel(next: DataOperation, onChange = vi.fn()) {
  render(
    <LocaleProvider initialLocale="en">
      <DataOperationSettingsPanel definition={next} sources={sources} onChange={onChange} />
    </LocaleProvider>,
  )
  return onChange
}

test('Editor_settings_render', () => {
  const onChange = renderPanel(definition)

  expect(screen.getByRole('group', { name: 'Data Operation settings' })).toBeTruthy()
  const source = screen.getByRole('combobox', { name: 'Data Source' }) as HTMLSelectElement
  expect(source.value).toBe('orders-read')
  expect(screen.getByRole('option', { name: 'orders-write (production)' })).toBeTruthy()
  expect((screen.getByRole('textbox', { name: 'SQL' }) as HTMLTextAreaElement).value).toBe(definition.sql)
  expect((screen.getByRole('checkbox', { name: 'Read only' }) as HTMLInputElement).checked).toBe(true)
  expect((screen.getByRole('spinbutton', { name: 'Timeout (seconds)' }) as HTMLInputElement).value).toBe('30')
  expect((screen.getByRole('spinbutton', { name: 'Max rows' }) as HTMLInputElement).value).toBe('100')

  fireEvent.change(source, { target: { value: 'orders-write' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...definition, dataSource: 'orders-write' })

  fireEvent.change(screen.getByRole('textbox', { name: 'SQL' }), { target: { value: 'select 1' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...definition, sql: 'select 1' })

  fireEvent.click(screen.getByRole('checkbox', { name: 'Read only' }))
  expect(onChange).toHaveBeenLastCalledWith({ ...definition, readOnly: false })

  fireEvent.change(screen.getByRole('spinbutton', { name: 'Timeout (seconds)' }), { target: { value: '60' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...definition, timeoutSeconds: 60 })

  fireEvent.change(screen.getByRole('spinbutton', { name: 'Max rows' }), { target: { value: '5000' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...definition, maxRows: 5000 })
  expect(onChange).toHaveBeenCalledTimes(5)
})

test('Panel_kind_rest_renders_method_path_query', () => {
  const rest: DataOperation = { ...definition, kind: 'rest', method: 'GET', path: '/customers/{id}/orders', query: { status: 'active' } }
  const onChange = renderPanel(rest)

  const kind = screen.getByRole('combobox', { name: 'Kind' }) as HTMLSelectElement
  expect(kind.value).toBe('rest')
  expect(screen.queryByRole('textbox', { name: 'SQL' })).toBeNull()
  expect(screen.queryByRole('checkbox', { name: 'Read only' })).toBeNull()
  expect((screen.getByRole('textbox', { name: 'Method' }) as HTMLInputElement).value).toBe('GET')
  expect((screen.getByRole('textbox', { name: 'Path' }) as HTMLInputElement).value).toBe('/customers/{id}/orders')
  expect((screen.getByRole('textbox', { name: 'Query (JSON)' }) as HTMLTextAreaElement).value)
    .toBe(JSON.stringify({ status: 'active' }))

  fireEvent.change(screen.getByRole('textbox', { name: 'Path' }), { target: { value: '/orders/{id}' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...rest, path: '/orders/{id}' })
})

test('Panel_kind_sqlserver_renders_sql_and_read_only', () => {
  const sqlServer: DataOperation = { ...definition, kind: 'sqlserver', sql: 'SELECT id FROM orders WHERE id = @id' }
  renderPanel(sqlServer)

  expect((screen.getByRole('combobox', { name: 'Kind' }) as HTMLSelectElement).value).toBe('sqlserver')
  expect((screen.getByRole('textbox', { name: 'SQL' }) as HTMLTextAreaElement).value)
    .toBe('SELECT id FROM orders WHERE id = @id')
  expect((screen.getByRole('checkbox', { name: 'Read only' }) as HTMLInputElement).checked).toBe(true)
  expect(screen.queryByRole('textbox', { name: 'Path' })).toBeNull()
  expect(screen.queryByRole('textbox', { name: 'To' })).toBeNull()
})

test('Panel_kind_smtp_renders_to_subject_body', () => {
  const smtp: DataOperation = {
    ...definition,
    kind: 'smtp',
    to: '{recipient}',
    subject: 'Order {orderNo} accepted',
    body: 'Your order was accepted.',
  }
  const onChange = renderPanel(smtp)

  expect((screen.getByRole('combobox', { name: 'Kind' }) as HTMLSelectElement).value).toBe('smtp')
  expect(screen.queryByRole('textbox', { name: 'SQL' })).toBeNull()
  expect((screen.getByRole('textbox', { name: 'To' }) as HTMLInputElement).value).toBe('{recipient}')
  expect((screen.getByRole('textbox', { name: 'Subject' }) as HTMLInputElement).value).toBe('Order {orderNo} accepted')
  expect((screen.getByRole('textbox', { name: 'Body' }) as HTMLTextAreaElement).value).toBe('Your order was accepted.')

  fireEvent.change(screen.getByRole('textbox', { name: 'Subject' }), { target: { value: 'Order {orderNo} rejected' } })
  expect(onChange).toHaveBeenLastCalledWith({ ...smtp, subject: 'Order {orderNo} rejected' })
})

test('Panel_kind_plugin_renders_only_the_shared_fields', () => {
  const plugin: DataOperation = {
    dataSource: 'orders-read', kind: 'plugin', inputs: definition.inputs, outputs: definition.outputs,
    readOnly: true, idempotent: true, timeoutSeconds: 30, maxRows: 100,
  }
  const onChange = renderPanel(plugin)

  expect((screen.getByRole('combobox', { name: 'Kind' }) as HTMLSelectElement).value).toBe('plugin')
  expect(screen.queryAllByRole('textbox')).toEqual([])
  expect(screen.getByRole('spinbutton', { name: 'Timeout (seconds)' })).toBeTruthy()
  expect(screen.getByRole('spinbutton', { name: 'Max rows' })).toBeTruthy()
  fireEvent.click(screen.getByRole('checkbox', { name: 'Read only' }))
  expect(onChange).toHaveBeenLastCalledWith({ ...plugin, readOnly: false })
})

// Publish refuses SQL, REST and SMTP settings on a plugin Operation, so the switch drops them.
test('Switching_to_plugin_drops_the_settings_of_other_kinds', () => {
  const onChange = renderPanel({
    ...definition, method: 'GET', path: '/x', query: {}, to: 'a@egx.test', subject: 's', body: 'b',
  })
  fireEvent.change(screen.getByRole('combobox', { name: 'Kind' }), { target: { value: 'plugin' } })
  const { sql: _sql, ...shared } = definition
  expect(onChange.mock.lastCall![0]).toStrictEqual({ ...shared, kind: 'plugin' })
})
