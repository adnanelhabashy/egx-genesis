import { expect, test } from 'vitest'
import { submissionValues } from './formValues'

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
