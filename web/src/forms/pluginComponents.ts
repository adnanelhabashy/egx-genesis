// Code Plugin Form components (#238, ADR-0056). Every shipped plugin class is bundled in
// both builds so a pinned Release keeps rendering after its plugin is disabled; the
// design palette asks the server which ones this Application may place.
import { Formio } from '@formio/js/form'
import { StarsComponent } from './plugins/stars'

export const PLUGIN_COMPONENTS = { stars: StarsComponent }

/** Shipped Form component plugin types; keep in step with the server's built-in manifests. */
export const PLUGIN_COMPONENT_TYPES: readonly string[] = ['stars']

/** Registers every shipped Form component plugin (Runtime and Studio). */
export function registerPluginComponents(): void {
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use({ components: PLUGIN_COMPONENTS })
}

/** The Form component plugins enabled for this Application; a failed request adds none. */
export async function enabledPluginComponents(application: string): Promise<readonly string[]> {
  try {
    const response = await fetch(
      `/api/design/applications/${encodeURIComponent(application)}/plugins?kind=FormComponent`,
      { credentials: 'same-origin' })
    if (!response.ok) return []
    const body: unknown = await response.json()
    if (typeof body !== 'object' || body === null || !('keys' in body)
      || !Array.isArray(body.keys))
      return []
    return body.keys.filter((key): key is string =>
      typeof key === 'string' && PLUGIN_COMPONENT_TYPES.includes(key))
  } catch {
    return []
  }
}
