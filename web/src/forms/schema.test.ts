import { describe, expect, test } from 'vitest'
import { inputKeys } from './schema'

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
