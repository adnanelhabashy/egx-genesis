import { describe, expect, test } from 'vitest'
import {
  builderEditFormLockdown, builderPaletteFor, editFormSettingKeys, SUPPORTED_TYPES,
} from './builder'
import { setPaletteLocale } from './paletteLocale'
import { PLUGIN_COMPONENT_TYPES, registerPluginComponents } from './pluginComponents'
import { StarsComponent } from './plugins/stars'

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

  test('the Stars plugin is locked down and hides settings that mean nothing for it', () => {
    registerPluginComponents()
    expect(Object.keys(builderEditFormLockdown)).toContain('stars')
    const keys = editFormSettingKeys('stars')
    for (const forbidden of [
      'logic', 'conditional', 'customDefaultValue', 'calculateValue', 'validate.custom', 'validate.json',
      'prefix', 'suffix', 'placeholder', 'validate.minLength', 'validate.maxLength', 'validate.pattern',
      'inputMask', 'displayMask',
    ]) expect(keys, `stars settings still offer ${forbidden}`).not.toContain(forbidden)
    expect(keys).toContain('validate.required')
  })

  test('the Stars palette title reads right in Arabic and English and needs the enabled list', () => {
    registerPluginComponents()
    expect(PLUGIN_COMPONENT_TYPES).toEqual(['stars'])
    try {
      setPaletteLocale('en')
      expect(StarsComponent.builderInfo.title).toBe('Stars')
      setPaletteLocale('ar')
      expect(StarsComponent.builderInfo.title).toBe('تقييم')
      expect(StarsComponent.schema().label).toBe('تقييم')
    } finally {
      setPaletteLocale('en')
    }
    const paletteComponents = (options: Record<string, unknown>): unknown => {
      const supported = options.supported
      return typeof supported === 'object' && supported !== null && 'components' in supported
        ? supported.components
        : undefined
    }
    expect(paletteComponents(builderPaletteFor('en'))).not.toHaveProperty('stars')
    expect(paletteComponents(builderPaletteFor('en', ['stars']))).toMatchObject({ stars: true })
  })
})
