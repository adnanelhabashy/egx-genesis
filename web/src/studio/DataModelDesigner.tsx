// The Studio's Data Model screen (ADR-0009, ADR-0017, issue #175): a Creator edits an
// Entity's fields and saves them as a per-Definition Draft (#209), or a Reviewer reads it.
// The field that caused a server rejection is marked from the Problem Details path.
import { useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'

export interface DataModelDesignerProps {
  application: string
  entity: string
}

type FieldType = 'string' | 'number' | 'integer' | 'boolean'
type LengthProperty = 'minLength' | 'maxLength'

interface FieldRow {
  name: string
  type: FieldType
  required: boolean
  min: string
  max: string
  minLength: string
  maxLength: string
}

type Status =
  | { kind: 'loading' }
  | { kind: 'ready' }
  | { kind: 'error'; message: string }

const fieldTypes: FieldType[] = ['string', 'number', 'integer', 'boolean']

function text(value: unknown): string {
  return value === undefined || value === null ? '' : String(value)
}

function rowFrom(value: unknown): FieldRow {
  const field = typeof value === 'object' && value !== null ? value as Record<string, unknown> : {}
  return {
    name: typeof field.name === 'string' ? field.name : '',
    type: fieldTypes.includes(field.type as FieldType) ? field.type as FieldType : 'string',
    required: field.required === true,
    min: text(field.min),
    max: text(field.max),
    minLength: text(field.minLength),
    maxLength: text(field.maxLength),
  }
}

// A Draft's content is the server's Data Model shape; anything else is shown, not saved over.
function rowsFrom(content: string | null): FieldRow[] | null {
  if (content === null) return []
  try {
    const parsed: unknown = JSON.parse(content)
    if (typeof parsed !== 'object' || parsed === null || !('fields' in parsed) || !Array.isArray(parsed.fields))
      return null
    return parsed.fields.map(rowFrom)
  } catch {
    return null
  }
}

function toDefinition(fields: FieldRow[]): string {
  return JSON.stringify({
    fields: fields.map((field) => {
      const json: Record<string, unknown> = { name: field.name, type: field.type, required: field.required }
      if (field.type === 'number' || field.type === 'integer') {
        if (field.min !== '') json.min = Number(field.min)
        if (field.max !== '') json.max = Number(field.max)
      }
      if (field.type === 'string') {
        if (field.minLength !== '') json.minLength = Number(field.minLength)
        if (field.maxLength !== '') json.maxLength = Number(field.maxLength)
      }
      return json
    }),
  })
}

// RFC 9457 problem details: the first message per path is what the Creator reads.
function firstErrors(body: unknown): Record<string, string> | null {
  if (typeof body !== 'object' || body === null
    || !('errors' in body) || typeof body.errors !== 'object' || body.errors === null)
    return null
  const errors: Record<string, string> = {}
  for (const [path, messages] of Object.entries(body.errors)) {
    if (Array.isArray(messages) && typeof messages[0] === 'string') errors[path] = messages[0]
    else if (typeof messages === 'string') errors[path] = messages
  }
  return errors
}

export default function DataModelDesigner({ application, entity }: DataModelDesignerProps) {
  const { t } = useLocale()
  const [key, setKey] = useState(entity)
  const [status, setStatus] = useState<Status>({ kind: 'loading' })
  const [fields, setFields] = useState<FieldRow[]>([])
  const [revision, setRevision] = useState(0)
  const [canEdit, setCanEdit] = useState(false)
  const [saved, setSaved] = useState<string[]>([])
  const [notice, setNotice] = useState('')
  const [validation, setValidation] = useState<Record<string, string>>({})
  const [saving, setSaving] = useState(false)

  const url = (target: string) =>
    `/api/design/applications/${encodeURIComponent(application)}/definitions/DataModel/${encodeURIComponent(target)}`

  async function load(target: string) {
    const response = await fetch(url(target), { credentials: 'same-origin' })
    setKey(target)
    setValidation({})
    setNotice('')
    if (response.status === 403) {
      setStatus({ kind: 'error', message: 'You cannot open this Application.' })
      return
    }
    if (response.status === 401) {
      setStatus({ kind: 'error', message: 'Sign in to build Data Models.' })
      return
    }
    if (!response.ok && response.status !== 404) {
      setStatus({ kind: 'error', message: `Could not load the Data Model (${response.status}).` })
      return
    }
    const body: unknown = response.status === 404
      ? { content: null, revision: 0, canEdit: true }
      : await response.json()
    const content = typeof body === 'object' && body !== null
      && 'content' in body && typeof body.content === 'string' ? body.content : null
    const rows = rowsFrom(content)
    if (rows === null) {
      setStatus({ kind: 'error', message: 'The Draft is not a Data Model.' })
      return
    }
    setFields(rows)
    setRevision(typeof body === 'object' && body !== null
      && 'revision' in body && typeof body.revision === 'number' ? body.revision : 0)
    setCanEdit(typeof body === 'object' && body !== null && 'canEdit' in body && body.canEdit === true)
    setStatus({ kind: 'ready' })
  }

  useEffect(() => {
    // The URL names the first Data Model; picking another one goes through load(). Its
    // setStates run after the await, so the effect syncs with the network, not with render.
    // oxlint-disable-next-line react/set-state-in-effect
    void load(entity).catch((error: unknown) => setStatus({ kind: 'error', message: String(error) }))
    // oxlint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function update(index: number, patch: Partial<FieldRow>) {
    setFields((rows) => rows.map((row, at) => at === index ? { ...row, ...patch } : row))
  }

  function startNew() {
    setKey('')
    setFields([])
    setRevision(0)
    setValidation({})
    setNotice('')
    setStatus({ kind: 'ready' })
  }

  async function save() {
    setNotice('')
    setValidation({})
    setSaving(true)
    try {
      const response = await fetch(url(key.trim()), {
        method: 'PUT',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ content: toDefinition(fields), expectedRevision: revision }),
      })
      if (response.status === 403) {
        setNotice('You cannot open this Application.')
        return
      }
      if (response.status === 409) {
        setNotice('Someone else saved this Data Model. Reload before saving.')
        return
      }
      if (response.status === 400) {
        const errors = firstErrors(await response.json().catch(() => undefined))
        if (errors !== null) {
          setValidation(errors)
          return
        }
        setNotice('Save failed (400).')
        return
      }
      if (!response.ok) {
        setNotice(`Save failed (${response.status}).`)
        return
      }
      const body: unknown = await response.json()
      if (typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number')
        setRevision(body.revision)
      setNotice('Draft saved.')
      const name = key.trim()
      if (name !== '') setSaved((keys) => keys.includes(name) ? keys : [...keys, name])
    } finally {
      setSaving(false)
    }
  }

  function errorFor(index: number, property: string): string | undefined {
    return validation[`fields[${index}].${property}`]
  }

  function errorSpan(index: number, property: string) {
    const message = errorFor(index, property)
    return message
      ? <span id={`field-${index}-${property}-error`}>{message}</span>
      : null
  }

  function describedBy(index: number, property: string): string | undefined {
    return errorFor(index, property) ? `field-${index}-${property}-error` : undefined
  }

  function constraint(index: number, property: LengthProperty | 'min' | 'max', whole: boolean) {
    return (
      <span>
        <label htmlFor={`field-${index}-${property}`}>Field {index + 1} {property}</label>
        <input id={`field-${index}-${property}`} type="number" min={whole ? 0 : undefined} step={whole ? 1 : undefined}
          value={fields[index][property]} disabled={!canEdit}
          aria-invalid={errorFor(index, property) ? true : undefined}
          aria-describedby={describedBy(index, property)}
          onChange={(event) => update(index, { [property]: event.target.value } as Partial<FieldRow>)} />
        {errorSpan(index, property)}
      </span>
    )
  }

  return (
    <main className="egx-page">
      <h1>Studio · Data Model designer</h1>
      <p>{application ? `Application: ${application}` : 'No Application selected.'}</p>
      <nav aria-label="Data Models">
        <h2>Data Models</h2>
        {saved.length === 0
          ? <p>No Data Models yet.</p>
          : <ul>{saved.map((name) => (
              <li key={name}><button type="button" onClick={() => void load(name)}>{name}</button></li>
            ))}</ul>}
        {canEdit && <button type="button" onClick={startNew}>New Data Model</button>}
      </nav>
      <section>
        <p>
          <label>Entity name <input value={key} disabled={!canEdit}
            onChange={(event) => setKey(event.target.value)} /></label>
        </p>
        <p>
          <label>Storage Mode <input value="Record Store" readOnly disabled /></label>
        </p>
        <div className="egx-toolbar">
          {canEdit && (
            <button type="button" onClick={() => void save()} disabled={saving || key.trim() === ''}>
              Save Draft
            </button>
          )}
          <button type="button" disabled={!canEdit}
            onClick={() => setFields((rows) => [...rows, { name: '', type: 'string', required: false, min: '', max: '', minLength: '', maxLength: '' }])}>
            Add field
          </button>
        </div>
        <p role="status" aria-live="polite">{notice}</p>
        {saving && <p>Saving…</p>}
        {status.kind === 'loading' && <p>{t('common.loading')}</p>}
        {status.kind === 'error' && <p role="alert">{status.message}</p>}
        {status.kind === 'ready' && !canEdit && <p>Read-only: a Reviewer cannot save.</p>}
        {validation.content && <p role="alert">{validation.content}</p>}
        {status.kind === 'ready' && (
          <table>
            <thead>
              <tr><th>Name</th><th>Type</th><th>Required</th><th>Constraints</th></tr>
            </thead>
            <tbody>
              {fields.map((field, index) => (
                <tr key={index} data-invalid={Object.keys(validation).some((path) => path.startsWith(`fields[${index}].`)) ? 'true' : undefined}>
                  <td>
                    <label htmlFor={`field-${index}-name`}>Field {index + 1} name</label>
                    <input id={`field-${index}-name`} value={field.name} disabled={!canEdit}
                      aria-invalid={errorFor(index, 'name') ? true : undefined}
                      aria-describedby={describedBy(index, 'name')}
                      onChange={(event) => update(index, { name: event.target.value })} />
                    {errorSpan(index, 'name')}
                  </td>
                  <td>
                    <label htmlFor={`field-${index}-type`}>Field {index + 1} type</label>
                    <select id={`field-${index}-type`} value={field.type} disabled={!canEdit}
                      aria-invalid={errorFor(index, 'type') ? true : undefined}
                      aria-describedby={describedBy(index, 'type')}
                      onChange={(event) => update(index, { type: event.target.value as FieldType })}>
                      {fieldTypes.map((type) => <option key={type} value={type}>{type}</option>)}
                    </select>
                    {errorSpan(index, 'type')}
                  </td>
                  <td>
                    <label htmlFor={`field-${index}-required`}>Field {index + 1} required</label>
                    <input id={`field-${index}-required`} type="checkbox" checked={field.required} disabled={!canEdit}
                      onChange={(event) => update(index, { required: event.target.checked })} />
                  </td>
                  <td>
                    {(field.type === 'number' || field.type === 'integer') && (
                      <>{constraint(index, 'min', false)}{constraint(index, 'max', false)}</>
                    )}
                    {field.type === 'string' && (
                      <>{constraint(index, 'minLength', true)}{constraint(index, 'maxLength', true)}</>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </main>
  )
}
