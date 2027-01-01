import { describe, expect, test } from 'vitest'
import { formFields, inputKeys, withoutButtons } from './schema'

describe('inputKeys', () => {
  test('collects data components and skips layout containers and buttons', () => {
    const keys = inputKeys([
      { type: 'textfield', key: 'amount' },
      { type: 'columns', key: 'layout', columns: [{ components: [{ type: 'number', key: 'copies' }] }] },
      { type: 'panel', key: 'panel', components: [{ type: 'select', key: 'kind' }] },
      { type: 'button', key: 'submit', action: 'submit' },
    ])

    expect([...keys]).toEqual(['amount', 'copies', 'kind'])
  })
})

describe('Detail List fields', () => {
  test('a grid child uses a dotted path and never collides with a header field', () => {
    const components = [
      { type: 'number', key: 'amount', label: 'Header amount' },
      {
        type: 'datagrid', key: 'lines', label: 'Lines', components: [
          { type: 'number', key: 'amount', label: 'Line amount' },
          { type: 'day', key: 'due', label: 'Due', dayFirst: true },
        ],
      },
    ]

    expect(formFields(components).map((field) => field.key))
      .toEqual(['amount', 'lines', 'lines.amount', 'lines.due'])
    expect(inputKeys(components)).toEqual(new Set(['amount', 'lines']))
    expect(formFields(components)[2].parent).toBe('lines')
    expect(formFields(components)[2].localKey).toBe('amount')
    expect(formFields(components)[2].label).toBe('Line amount')
    expect(formFields(components)[3].dayFirst).toBe(true)
  })

  test('withoutButtons drops buttons at any depth and keeps everything else', () => {
    const field = { type: 'textfield', key: 'name' }
    const button = { type: 'button', key: 'submit', action: 'submit' }
    expect(withoutButtons({ entity: 'Claim', components: [
      field, button,
      { type: 'panel', key: 'p', components: [button, field] },
      { type: 'columns', key: 'c', columns: [{ width: 6, components: [field] }, { width: 6, components: [button] }] },
    ] })).toEqual({ entity: 'Claim', components: [
      field,
      { type: 'panel', key: 'p', components: [field] },
      { type: 'columns', key: 'c', columns: [{ width: 6, components: [field] }, { width: 6, components: [] }] },
    ] })
  })
})
