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

test('Editor_settings_render', () => {
  const onChange = vi.fn()
  render(
    <LocaleProvider initialLocale="en">
      <DataOperationSettingsPanel
        definition={definition}
        sources={[
          { key: 'orders-read', mode: 'test', writable: false },
          { key: 'orders-write', mode: 'production', writable: true },
        ]}
        onChange={onChange}
      />
    </LocaleProvider>,
  )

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
