// The Studio's Form screen (ADR-0003, ADR-0025): a Creator loads the Application's Draft,
// builds the Form visually and saves it; a Reviewer publishes it (rejections from the
// ADR-0017 allowlist are shown). Studio is served on the platform domain in dev and test
// only (ADR-0035), so the Application is named in the URL.
import { useEffect, useMemo, useRef, useState } from 'react'
import { csrfToken } from '../csrf'
import FormBuilder from '../forms/FormBuilder'
import { formFields, isFormSchema, type FormFieldInfo, type FormSchema } from '../forms/schema'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { readRuleSet, type RuleDefinition } from '../rules/definition'
import DataModelDesigner from './DataModelDesigner'
import RuleEditor from './RuleEditor'

type Notice = { key: StringKey; detail?: string }
type Status =
  | { kind: 'loading' }
  | { kind: 'ready'; schema: FormSchema }
  | { kind: 'error'; message: Notice }

const search = new URLSearchParams(location.search)
const application = search.get('application')
const emptyForm: FormSchema = { display: 'form', components: [] }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

function parseForm(content: string): FormSchema {
  const parsed: unknown = JSON.parse(content)
  if (!isFormSchema(parsed)) throw new Error('invalid_schema')
  return parsed
}

export default function StudioApp() {
  return search.get('screen') === 'data-model'
    ? <DataModelDesigner application={application ?? ''} entity={search.get('entity') ?? ''} />
    : <FormBuilderScreen />
}

function FormBuilderScreen() {
  const { t } = useLocale()
  const notFound = location.pathname !== '/' && location.pathname !== '/studio.html'
  const url = application ? `/api/design/applications/${encodeURIComponent(application)}` : null
  const [status, setStatus] = useState<Status>(url
    ? { kind: 'loading' }
    : { kind: 'error', message: { key: 'studio.addApplication' } })
  const [notice, setNotice] = useState<Notice | null>(null)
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
    if (!url || notFound) return
    let active = true
    void (async () => {
      const response = await fetch(`${url}/draft`, { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 401) {
        setStatus({ kind: 'error', message: { key: 'studio.signIn' } })
        return
      }
      if (response.status === 404) {
        setStatus({ kind: 'ready', schema: emptyForm })
        return
      }
      if (!response.ok) {
        setStatus({ kind: 'error', message: { key: 'studio.loadFailed', detail: `${response.status}` } })
        return
      }
      const content = readContent(await response.json())
      if (content === undefined) {
        setStatus({ kind: 'error', message: { key: 'studio.noContent' } })
        return
      }
      const schema = parseForm(content)
      latest.current = schema
      setEntity(typeof schema.entity === 'string' ? schema.entity : '')
      const loadedRules = readRuleSet(schema)
      if (loadedRules === null) {
        setRulesInvalid(true)
        setNotice({ key: 'studio.unknownRules' })
        setRules([])
      } else {
        setRulesInvalid(false)
        setRules(loadedRules)
      }
      setFields(formFields(schema.components))
      setStatus({ kind: 'ready', schema })
    })().catch((error: unknown) => {
      if (!active) return
      const key = error instanceof Error && error.message === 'invalid_schema'
        ? 'studio.invalidSchema'
        : 'studio.loadFailed'
      setStatus({ kind: 'error', message: { key } })
    })
    return () => { active = false }
  }, [url, notFound])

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
    setNotice(null)
    if (rulesInvalid) {
      setNotice({ key: 'studio.fixRules' })
      return
    }
    const response = await send('PUT')
    setNotice(response.status === 204
      ? { key: 'studio.saved' }
      : { key: 'studio.saveFailed', detail: `${response.status}` })
  }

  async function publish() {
    setNotice(null)
    const response = await send('POST')
    if (response.ok) {
      const body: unknown = await response.json()
      const release = typeof body === 'object' && body !== null && 'release' in body ? body.release : '?'
      setNotice({ key: 'studio.published', detail: String(release) })
      return
    }
    const body: unknown = await response.json().catch(() => undefined)
    const errors = typeof body === 'object' && body !== null && 'errors' in body && Array.isArray(body.errors)
      ? body.errors.join('; ')
      : undefined
    setNotice(errors
      ? { key: 'studio.publishFailed', detail: errors }
      : { key: 'studio.publishFailed', detail: `${response.status}` })
  }

  return (
    <main className="egx-page">
      <header>
        <h1>{t('studio.title')}</h1>
        <LanguageSwitch />
      </header>
      <p>{application ? `${t('studio.application')}: ${application}` : t('studio.noApplication')}</p>
      {notFound ? (
        <p role="alert">{t('error.notFound')}</p>
      ) : (
        <>
          <p>
            <label>
              {t('studio.entity')}{' '}
              <input value={entity} onChange={(event) => setEntity(event.target.value)}
                placeholder="Disclosure" disabled={status.kind !== 'ready'} />
            </label>
          </p>
          <div className="egx-toolbar">
            <button type="button" onClick={save} disabled={status.kind !== 'ready'}>{t('studio.saveDraft')}</button>
            <button type="button" onClick={publish} disabled={status.kind !== 'ready'}>{t('studio.publish')}</button>
          </div>
          <p role="status" aria-live="polite">
            {notice && (notice.key === 'studio.published'
              ? t(notice.key).replace('{release}', notice.detail ?? '')
              : `${t(notice.key)}${notice.detail ? ` (${notice.detail})` : ''}`)}
          </p>
          {status.kind === 'loading' && <p>{t('common.loading')}</p>}
          {status.kind === 'error' && (
            <p role="alert">
              {t(status.message.key)}{status.message.detail ? ` (${status.message.detail})` : ''}
            </p>
          )}
          {status.kind === 'ready' && (
            <>
              <FormBuilder schema={builderDocument} onChange={(schema) => {
                latest.current = schema
                setFields(formFields(schema.components))
              }} />
              <RuleEditor rules={rules} fields={fields} onChange={setRules} />
            </>
          )}
        </>
      )}
    </main>
  )
}
