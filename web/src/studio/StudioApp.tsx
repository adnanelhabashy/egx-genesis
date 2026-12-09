// The Studio's Form screen (ADR-0003, ADR-0025): a Creator loads the Application's Draft,
// builds the Form visually and saves it; a Reviewer publishes it (rejections from the
// ADR-0017 allowlist are shown). Studio is served on the platform domain in dev and test
// only (ADR-0035), so the Application is named in the URL.
import { useEffect, useMemo, useRef, useState } from 'react'
import { csrfToken } from '../csrf'
import FormBuilder from '../forms/FormBuilder'
import { formFields, isFormSchema, type FormFieldInfo, type FormSchema } from '../forms/schema'
import { readRuleSet, type RuleDefinition } from '../rules/definition'
import RuleEditor from './RuleEditor'

type Status =
  | { kind: 'loading' }
  | { kind: 'ready'; schema: FormSchema }
  | { kind: 'error'; message: string }

const application = new URLSearchParams(location.search).get('application')
const emptyForm: FormSchema = { display: 'form', components: [] }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

function parseForm(content: string): FormSchema {
  const parsed: unknown = JSON.parse(content)
  if (!isFormSchema(parsed)) throw new Error('The Draft is not a Form.io schema.')
  return parsed
}

export default function StudioApp() {
  const url = application ? `/api/design/applications/${encodeURIComponent(application)}` : null
  const [status, setStatus] = useState<Status>(url
    ? { kind: 'loading' }
    : { kind: 'error', message: 'Add ?application=<slug> to the Studio URL.' })
  const [notice, setNotice] = useState('')
  const [entity, setEntity] = useState('')
  const [rules, setRules] = useState<RuleDefinition[]>([])
  const [fields, setFields] = useState<FormFieldInfo[]>([])
  const [rulesInvalid, setRulesInvalid] = useState(false)
  const latest = useRef<FormSchema>(emptyForm)
  const builderDocument = useMemo(() => {
    if (status.kind !== 'ready') return emptyForm
    const { rules: _, ...rest } = status.schema
    return rest
  }, [status])

  useEffect(() => {
    if (!url) return
    let active = true
    void (async () => {
      const response = await fetch(`${url}/draft`, { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 401) {
        setStatus({ kind: 'error', message: 'Sign in to build Forms.' })
        return
      }
      if (response.status === 404) {
        setStatus({ kind: 'ready', schema: emptyForm })
        return
      }
      if (!response.ok) {
        setStatus({ kind: 'error', message: `Could not load the Draft (${response.status}).` })
        return
      }
      const content = readContent(await response.json())
      if (content === undefined) {
        setStatus({ kind: 'error', message: 'The Draft response has no content.' })
        return
      }
      const schema = parseForm(content)
      latest.current = schema
      setEntity(typeof schema.entity === 'string' ? schema.entity : '')
      const loadedRules = readRuleSet(schema)
      if (loadedRules === null) {
        setRulesInvalid(true)
        setNotice('The Draft contains Rules in an unknown format; fix the JSON before saving.')
        setRules([])
      } else {
        setRulesInvalid(false)
        setRules(loadedRules)
      }
      setFields(formFields(schema.components))
      setStatus({ kind: 'ready', schema })
    })().catch((error: unknown) => {
      if (active) setStatus({ kind: 'error', message: String(error) })
    })
    return () => { active = false }
  }, [url])

  async function send(method: 'PUT' | 'POST'): Promise<Response> {
    return fetch(method === 'PUT' ? `${url}/draft` : `${url}/publish`, {
      method,
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
      ...(method === 'PUT' ? { body: JSON.stringify({ content: JSON.stringify(bound()) }) } : {}),
    })
  }

  // Entity and Rules live at the schema root; they are kept out of the builder's schema so
  // editing components never drops them (Form.io writes back only what it knows).
  function bound(): FormSchema {
    const next = { ...latest.current }
    if (entity.trim()) next.entity = entity.trim()
    else delete next.entity
    if (rules.length > 0) next.rules = rules
    else delete next.rules
    return next
  }

  async function save() {
    setNotice('')
    if (rulesInvalid) {
      setNotice('Fix the Rules before saving this Draft.')
      return
    }
    const response = await send('PUT')
    setNotice(response.status === 204 ? 'Draft saved.' : `Save failed (${response.status}).`)
  }

  async function publish() {
    setNotice('')
    const response = await send('POST')
    if (response.ok) {
      const body: unknown = await response.json()
      const release = typeof body === 'object' && body !== null && 'release' in body ? body.release : '?'
      setNotice(`Release ${String(release)} published.`)
      return
    }
    const body: unknown = await response.json().catch(() => undefined)
    const errors = typeof body === 'object' && body !== null && 'errors' in body && Array.isArray(body.errors)
      ? body.errors.join('; ')
      : `Publish failed (${response.status}).`
    setNotice(errors)
  }

  return (
    <main className="egx-page">
      <h1>Studio · Form builder</h1>
      <p>{application ? `Application: ${application}` : 'No Application selected.'}</p>
      <p>
        <label>
          {'Entity '}
          <input value={entity} onChange={(event) => setEntity(event.target.value)}
            placeholder="Disclosure" disabled={status.kind !== 'ready'} />
        </label>
      </p>
      <div className="egx-toolbar">
        <button type="button" onClick={save} disabled={status.kind !== 'ready'}>Save Draft</button>
        <button type="button" onClick={publish} disabled={status.kind !== 'ready'}>Publish</button>
      </div>
      <p role="status" aria-live="polite">{notice}</p>
      {status.kind === 'loading' && <p>Loading…</p>}
      {status.kind === 'error' && <p role="alert">{status.message}</p>}
      {status.kind === 'ready' && (
        <>
          <FormBuilder schema={builderDocument} onChange={(schema) => {
            latest.current = schema
            setFields(formFields(schema.components))
          }} />
          <RuleEditor rules={rules} fields={fields} onChange={setRules} />
        </>
      )}
    </main>
  )
}
