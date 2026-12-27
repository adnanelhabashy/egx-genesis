import { afterEach, describe, expect, test, vi } from 'vitest'
import { enabledPluginComponents, PLUGIN_COMPONENT_TYPES } from './pluginComponents'

function response(status: number, body: unknown): Response {
  return {
    ok: status >= 200 && status < 300,
    status,
    json: async () => body,
  } as unknown as Response
}

describe('Form component plugins', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  test('shipped plugin list is separate and stable', () => {
    expect(PLUGIN_COMPONENT_TYPES).toEqual(['stars'])
  })

  test('enabledPluginComponents reads the design route and filters to shipped types', async () => {
    const send = vi.fn(async (input: RequestInfo | URL) => {
      expect(String(input)).toBe('/api/design/applications/demo/plugins?kind=FormComponent')
      return response(200, { keys: ['stars', 'unknown'] })
    })
    vi.stubGlobal('fetch', send)

    expect(await enabledPluginComponents('demo')).toEqual(['stars'])
    expect(send).toHaveBeenCalledTimes(1)
  })

  test('a failed plugin request adds nothing instead of breaking Studio', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => response(500, { error: 'boom' })))
    expect(await enabledPluginComponents('demo')).toEqual([])

    vi.stubGlobal('fetch', vi.fn(async () => { throw new Error('offline') }))
    expect(await enabledPluginComponents('demo')).toEqual([])
  })
})
