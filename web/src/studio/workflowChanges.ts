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

export interface Change {
  path: string
  kind?: 'added' | 'changed' | 'removed'
  /** The expression's language, when it is code. */
  language?: string
  /** What it was and what it is now; null is empty, undefined is nothing to show. */
  before?: string | null
  after?: string | null
}

/** Elsa keeps every activity input as { type: 'JavaScript', value: '…' }. */
function expressionType(value: unknown): string | undefined {
  return isObject(value) && typeof value.type === 'string' && 'value' in value && typeof value.id !== 'string'
    ? value.type : undefined
}

function codeLanguage(type: string | undefined): string | undefined {
  return type === 'Literal' || type === 'Object' ? undefined : type
}

function isEmpty(value: unknown): boolean {
  return value === null || value === undefined || value === ''
}

function text(value: unknown): string | null {
  if (isEmpty(value)) return null
  return typeof value === 'string' ? value : JSON.stringify(value, null, 2)
}

export function workflowChanges(active: unknown, draft: unknown): Change[] {
  if (JSON.stringify(active) === JSON.stringify(draft)) return []
  if (!isObject(draft)) return [{ path: 'removed', kind: 'removed' }]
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

  const changes: Change[] = []
  /** Every filled expression inside an item that is new or gone: its name alone would hide its code. */
  const expressions = (value: unknown, path: string, kind: 'added' | 'removed'): void => {
    if (Array.isArray(value)) {
      value.forEach((item, index) => expressions(item, `${path}.${label(isObject(item) ? item : undefined, identity(item) ?? String(index + 1))}`, kind))
      return
    }
    if (!isObject(value)) return
    const type = expressionType(value)
    if (type !== undefined) {
      if (!isEmpty(value.value))
        changes.push({ path: `${path}.value`, kind, language: codeLanguage(type),
          [kind === 'added' ? 'after' : 'before']: text(value.value) })
      return
    }
    for (const key of Object.keys(value).sort()) expressions(value[key], `${path}.${key}`, kind)
  }
  const whole = (item: Json, path: string, kind: 'added' | 'removed'): void => {
    const side = kind === 'added' ? 'after' : 'before'
    if (isObject(item.source) && isObject(item.target)) {
      changes.push({ path, kind })
      return
    }
    if (typeof item.id === 'string' && typeof item.type === 'string') {
      changes.push({ path, kind, [side]: item.type })
      if (kind === 'added') expressions(item, path, kind)
      return
    }
    const listed = changes.length
    expressions(item, path, kind)
    if (changes.length === listed) changes.push({ path, kind, [side]: text(item) })
  }
  const walk = (from: unknown, to: unknown, path: string, language?: string): void => {
    if (JSON.stringify(from ?? null) === JSON.stringify(to ?? null)) return
    if (isObject(from) && isObject(to)) {
      const type = codeLanguage(expressionType(to) ?? expressionType(from))
      for (const key of [...new Set([...Object.keys(from), ...Object.keys(to)])].sort()) {
        // Where a box or a line is drawn changes nothing that runs.
        if (key === 'nodeId' || key === 'vertices' || (key === 'designer' && path.endsWith('metadata'))) continue
        // Outside a flowchart the order of the list is the order the activities run in.
        if (key === 'activities' && !Array.isArray(to.connections) && reordered(from[key], to[key]))
          changes.push({ path: path ? `${path}.activities.order` : 'activities.order', kind: 'changed',
            before: order(from[key]), after: order(to[key]) })
        walk(from[key], to[key], path ? `${path}.${key}` : key === 'root' ? '' : key, key === 'value' ? type : undefined)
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
    if (isEmpty(from) && isObject(to)) whole(to, path || 'content', 'added')
    else if (isEmpty(to) && isObject(from)) whole(from, path || 'content', 'removed')
    else changes.push({ path: path || 'content', kind: 'changed', language, before: text(from), after: text(to) })
  }
  const order = (list: unknown): string => (list as unknown[])
    .map((item) => label(isObject(item) ? item : undefined, identity(item) ?? '?')).join('\n')

  walk(before, draft, '')
  // The first activity itself is not in any list, so its own inputs would stay unseen.
  if (!isObject(active) && isObject(draft.root)) {
    for (const key of Object.keys(draft.root).filter((name) => !Array.isArray((draft.root as Json)[name])))
      expressions(draft.root[key], key, 'added')
  }
  if (changes.length > 0) return changes.sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))
  return [{ path: isObject(active) ? 'layout' : 'content' }]
}

/** Characters that are invisible or reorder the text around them can make code read differently
 *  from what runs, so they are written out. */
export function visible(value: string): string {
  return value.replace(/[\u061C\u200B-\u200F\u202A-\u202E\u2060-\u2069\uFEFF]/g,
    (character) => `⟨U+${character.charCodeAt(0).toString(16).toUpperCase().padStart(4, '0')}⟩`)
}

function reordered(from: unknown, to: unknown): boolean {
  if (!Array.isArray(from) || !Array.isArray(to)) return false
  const old = from.map(identity)
  const next = to.map(identity)
  return JSON.stringify(old.filter((id) => next.includes(id))) !== JSON.stringify(next.filter((id) => old.includes(id)))
}
