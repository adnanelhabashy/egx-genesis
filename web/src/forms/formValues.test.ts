import { expect, test } from 'vitest'
import { taskSubmission } from '../runtime/taskForm'
import { displayValues, submissionValues } from './formValues'

const schema = {
  display: 'form',
  entity: 'Disclosure',
  components: [
    { type: 'textfield', key: 'title', label: 'Title' },
    { type: 'day', key: 'incidentDate', label: 'Incident date' },
    { type: 'day', key: 'filedOn', label: 'Filed on', dayFirst: true },
    { type: 'datetime', key: 'at', label: 'At' },
  ],
}

// #184: a Form.io day submits MM/DD/YYYY (DD/MM/YYYY with dayFirst) and a datetime submits
// ISO-8601 with an offset. The server validates and canonicalises those formats, so a
// non-empty value is sent exactly as Form.io produced it.
test('Form_io_day_and_datetime_values_are_sent_unchanged', () => {
  expect(submissionValues(schema, {
    title: 'Disclosure',
    incidentDate: '12/14/2026',
    filedOn: '14/12/2026',
    at: '2026-12-11T14:30:00+02:00',
  })).toEqual({
    title: 'Disclosure',
    incidentDate: '12/14/2026',
    filedOn: '14/12/2026',
    at: '2026-12-11T14:30:00+02:00',
  })
})

test('Empty_and_partial_day_values_are_omitted_on_create', () => {
  for (const value of ['', '00/00/0000', '12/00/2026', '00/14/2026', '12/14/0000']) {
    const data = submissionValues(schema, { incidentDate: value })
    expect('incidentDate' in data).toBe(false)
  }
})

test('An_update_sends_null_for_a_cleared_date', () => {
  expect(submissionValues(schema, { incidentDate: '00/00/0000' }, 'null').incidentDate).toBeNull()
  expect(submissionValues(schema, { at: '' }, 'null').at).toBeNull()
})

test('An_empty_datetime_is_omitted_and_non_empty_values_pass_through', () => {
  expect(submissionValues(schema, { incidentDate: '2026-12-14' }).incidentDate).toBe('2026-12-14')
  expect('at' in submissionValues(schema, { at: '' })).toBe(false)
  // No offset: left for the server to refuse rather than guessed at from the browser clock.
  expect(submissionValues(schema, { at: '2026-12-11T14:30:00' }).at).toBe('2026-12-11T14:30:00')
})

const gridSchema = {
  display: 'form',
  entity: 'Invoice',
  components: [
    {
      type: 'datagrid', key: 'lines', label: 'Lines', components: [
        { type: 'textfield', key: 'sku', label: 'SKU' },
        { type: 'day', key: 'due', label: 'Due' },
        { type: 'day', key: 'filed', label: 'Filed', dayFirst: true },
        { type: 'datetime', key: 'at', label: 'At' },
      ],
    },
  ],
}

test('grid day cells display as Form.io dates per row and keep _rowId', () => {
  const input = {
    lines: [
      { _rowId: 'a1', sku: 'A', due: '2026-12-14', filed: '2026-12-15', at: '2026-12-11T14:30:00Z' },
      { _rowId: 'a2', sku: 'B', due: null },
    ],
  }
  const display = displayValues(gridSchema, input)
  expect(display).toEqual({
    lines: [
      { _rowId: 'a1', sku: 'A', due: '12/14/2026', filed: '15/12/2026', at: '2026-12-11T14:30:00Z' },
      { _rowId: 'a2', sku: 'B', due: null },
    ],
  })
  expect(input.lines[0].due).toBe('2026-12-14')
})

test('empty and partial day placeholders are removed per row on create and nulled on update', () => {
  const input = {
    lines: [
      { _rowId: 'a1', sku: 'A', due: '00/00/0000', filed: '', at: '' },
      { _rowId: 'a2', sku: 'B', due: '00/14/2026', filed: '12/00/2026', at: '2026-12-11T14:30:00+02:00' },
    ],
  }
  expect(submissionValues(gridSchema, input)).toEqual({
    lines: [
      { _rowId: 'a1', sku: 'A' },
      { _rowId: 'a2', sku: 'B', at: '2026-12-11T14:30:00+02:00' },
    ],
  })
  expect(submissionValues(gridSchema, input, 'null')).toEqual({
    lines: [
      { _rowId: 'a1', sku: 'A', due: null, filed: null, at: null },
      { _rowId: 'a2', sku: 'B', due: null, filed: null, at: '2026-12-11T14:30:00+02:00' },
    ],
  })
  expect(input.lines[0].due).toBe('00/00/0000')
})

test('a cleared number cell on a stored row sends null while a new row stays absent', () => {
  const schema = {
    display: 'form',
    entity: 'Invoice',
    components: [
      {
        type: 'datagrid', key: 'lines', label: 'Lines', components: [
          { type: 'textfield', key: 'sku', label: 'SKU' },
          { type: 'number', key: 'amount', label: 'Amount' },
          { type: 'textfield', key: 'note', label: 'Note' },
        ],
      },
    ],
  }
  const input = {
    lines: [
      { _rowId: 'a1', sku: 'A', note: 'stored' },
      { sku: 'B' },
    ],
  }
  const submitted = submissionValues(schema, input, 'null')
  expect(submitted).toEqual({
    lines: [
      { _rowId: 'a1', sku: 'A', note: 'stored', amount: null },
      { sku: 'B' },
    ],
  })
  // taskSubmission then drops the cell this step cannot write (note) but keeps the writable
  // null clear and the _rowId.
  expect(taskSubmission(submitted, ['lines', 'lines.sku', 'lines.amount'])).toEqual({
    lines: [
      { _rowId: 'a1', sku: 'A', amount: null },
      { sku: 'B' },
    ],
  })
})

test('a cleared stars field is omitted on create and sent as null on update', () => {
  const schema = {
    display: 'form',
    entity: 'Review',
    components: [{ type: 'stars', key: 'rating', label: 'Rating' }],
  }

  expect(submissionValues(schema, { rating: 4 })).toEqual({ rating: 4 })
  expect(submissionValues(schema, { rating: null })).toEqual({})
  expect(submissionValues(schema, {}, 'null')).toEqual({ rating: null })
  expect(submissionValues(schema, { rating: null }, 'null')).toEqual({ rating: null })
  expect(submissionValues(schema, { rating: '' }, 'null')).toEqual({ rating: null })
})
