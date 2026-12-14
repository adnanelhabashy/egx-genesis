import { expect, test } from 'vitest'
import { dataModelValues } from './formValues'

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

// #184: a Form.io day submits MM/DD/YYYY (DD/MM/YYYY with dayFirst); the Data Model's
// date field takes YYYY-MM-DD. A datetime submits ISO-8601 with an offset; the wire format
// is UTC. Values that are already in wire format pass through untouched.
test('Form_io_dates_become_Data_Model_wire_values', () => {
  expect(dataModelValues(schema, {
    title: 'Disclosure',
    incidentDate: '12/14/2026',
    filedOn: '14/12/2026',
    at: '2026-12-11T14:30:00+02:00',
  })).toEqual({
    title: 'Disclosure',
    incidentDate: '2026-12-14',
    filedOn: '2026-12-14',
    at: '2026-12-11T12:30:00Z',
  })
})

test('Empty_and_partial_day_values_become_null', () => {
  expect(dataModelValues(schema, { incidentDate: '' }).incidentDate).toBeNull()
  expect(dataModelValues(schema, { incidentDate: '00/00/0000' }).incidentDate).toBeNull()
  expect(dataModelValues(schema, { incidentDate: '12/00/2026' }).incidentDate).toBeNull()
  expect(dataModelValues(schema, { incidentDate: '00/14/2026' }).incidentDate).toBeNull()
  expect(dataModelValues(schema, { incidentDate: '12/14/0000' }).incidentDate).toBeNull()
})

test('An_ISO_day_and_an_empty_datetime_pass_through_as_wire_values', () => {
  expect(dataModelValues(schema, { incidentDate: '2026-12-14' }).incidentDate).toBe('2026-12-14')
  expect(dataModelValues(schema, { at: '' }).at).toBeNull()
  // No offset: left for the server to refuse rather than guessed at from the browser clock.
  expect(dataModelValues(schema, { at: '2026-12-11T14:30:00' }).at).toBe('2026-12-11T14:30:00')
})
