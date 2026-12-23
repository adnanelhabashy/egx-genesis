import { describe, expect, test } from 'vitest'
import { builderEditFormLockdown, editFormSettingKeys, SUPPORTED_TYPES } from './builder'

describe('Form.io builder lockdown', () => {
  test('the Data Grid palette entry exists and its edit form hides every escape hatch', () => {
    expect(SUPPORTED_TYPES).toContain('datagrid')
    expect(Object.keys(builderEditFormLockdown)).toContain('datagrid')
    const keys = editFormSettingKeys('datagrid')
    for (const forbidden of [
      'conditionalAddButton', 'enableRowGroups', 'rowGroups', 'groupToggle',
      'logic', 'conditional', 'customDefaultValue', 'calculateValue', 'validate.custom',
    ]) expect(keys, `grid settings still offer ${forbidden}`).not.toContain(forbidden)
    expect(keys).toContain('initEmpty')
    expect(keys).toContain('reorder')
  })
})
