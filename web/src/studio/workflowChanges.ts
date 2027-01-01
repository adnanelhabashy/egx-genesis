// What a Reviewer must see of a Workflow (ADR-0026, #527). Elsa moves an edited activity to the end
// of its list, so activities are matched by id, never by position, and named as the Creator named them.

type Json = Record<string, unknown>

function isObject(value: unknown): value is Json {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function connectionEnd(end: unknown): string {
  if (!isObject(end)) return '?'
  return `${String(end.activity)}${typeof end.port === 'string' ? `.${end.port}` : ''}`
}

function identity(item: unknown): string | null {
  if (!isObject(item)) return null
  if (isObject(item.source) && isObject(item.target))
    return `${connectionEnd(item.source)} → ${connectionEnd(item.target)}`
  if (typeof item.id === 'string' && item.id) return item.id
  return typeof item.name === 'string' && item.name ? item.name : null
}

/** Null when an item has no identity of its own or shares it: such a list is compared whole. */
function byIdentity(list: unknown[]): Map<string, Json> | null {
  const map = new Map<string, Json>()
  for (const item of list) {
    const id = identity(item)
    if (id === null || map.has(id)) return null
    map.set(id, item as Json)
  }
  return map
}

/** Activity names by id. A name two activities share says nothing, so those keep their id. */
function activityNames(...roots: unknown[]): Map<string, string> {
  const names = new Map<string, string>()
  const visit = (value: unknown): void => {
    if (Array.isArray(value)) value.forEach(visit)
    else if (isObject(value)) {
      if (typeof value.id === 'string' && typeof value.type === 'string' && typeof value.name === 'string' && value.name)
        names.set(value.id, value.name)
      Object.values(value).forEach(visit)
    }
  }
  roots.forEach(visit)
  const uses = new Map<string, number>()
  for (const name of names.values()) uses.set(name, (uses.get(name) ?? 0) + 1)
  return new Map([...names].filter(([, name]) => uses.get(name) === 1))
}

function emptied(value: Json): Json {
  return Object.fromEntries(Object.entries(value).map(([key, item]) => [key, Array.isArray(item) ? [] : item]))
}

export function workflowChanges(active: unknown, draft: unknown): string[] {
  if (JSON.stringify(active) === JSON.stringify(draft)) return []
  if (!isObject(draft)) return ['removed']
  // A new Workflow lists everything in it, as if it had started from an empty one.
  const before = isObject(active) ? active
    : { ...emptied(draft), root: isObject(draft.root) ? emptied(draft.root) : null }
  const names = activityNames(before, draft)
  const label = (item: Json | undefined, id: string) => {
    if (item && isObject(item.source) && isObject(item.target)) {
      const end = (value: unknown) => connectionEnd(isObject(value)
        ? { ...value, activity: names.get(String(value.activity)) ?? value.activity } : value)
      return `${end(item.source)} → ${end(item.target)}`
    }
    if (names.has(id)) return names.get(id)!
    return item && typeof item.type !== 'string' && typeof item.name === 'string' && item.name ? item.name : id
  }

  const changes = new Set<string>()
  const walk = (from: unknown, to: unknown, path: string): void => {
    if (JSON.stringify(from ?? null) === JSON.stringify(to ?? null)) return
    if (isObject(from) && isObject(to)) {
      for (const key of [...new Set([...Object.keys(from), ...Object.keys(to)])].sort()) {
        // Where a box or a line is drawn changes nothing that runs.
        if (key === 'nodeId' || key === 'vertices' || (key === 'designer' && path.endsWith('metadata'))) continue
        // Outside a flowchart the order of the list is the order the activities run in.
        if (key === 'activities' && !Array.isArray(to.connections) && reordered(from[key], to[key]))
          changes.add(path ? `${path}.activities.order` : 'activities.order')
        walk(from[key], to[key], path ? `${path}.${key}` : key === 'root' ? '' : key)
      }
      return
    }
    if (Array.isArray(from) && Array.isArray(to)) {
      const old = byIdentity(from)
      const next = byIdentity(to)
      if (old && next) {
        for (const id of new Set([...old.keys(), ...next.keys()]))
          walk(old.get(id), next.get(id), `${path}.${label(next.get(id) ?? old.get(id), id)}`)
        return
      }
    }
    changes.add(path || 'content')
  }
  walk(before, draft, '')
  if (changes.size > 0) return [...changes].sort()
  return [isObject(active) ? 'layout' : 'content']
}

function reordered(from: unknown, to: unknown): boolean {
  if (!Array.isArray(from) || !Array.isArray(to)) return false
  const old = from.map(identity)
  const next = to.map(identity)
  return JSON.stringify(old.filter((id) => next.includes(id))) !== JSON.stringify(next.filter((id) => old.includes(id)))
}
