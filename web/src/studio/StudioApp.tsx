// The Studio's Form editor (ADR-0003, ADR-0025): a Creator loads the Form Definition's Draft,
// builds the Form visually and saves it with its expected revision (#209); a Reviewer publishes
// it (rejections from the ADR-0017 allowlist are shown). The shell supplies the Application,
// Definition key and LanguageSwitch.
import { useEffect, useMemo, useRef, useState } from 'react'
import { csrfToken } from '../csrf'
import FormBuilder from '../forms/FormBuilder'
import { formFields, isFormSchema, type FormFieldInfo, type FormSchema } from '../forms/schema'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { readRuleSet, type RuleDefinition } from '../rules/definition'
import RuleEditor from './RuleEditor'

export interface StudioAppProps {
  application: string
  definitionKey: string
}

type Notice = { key: StringKey; detail?: string }
type Status =
  | { kind: 'loading' }
  | { kind: 'ready'; schema: FormSchema }
  | { kind: 'error'; message: Notice }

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

export default function StudioApp({ application, definitionKey }: StudioAppProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/Form/${encodeURIComponent(definitionKey)}`
  const [status, setStatus] = useState<Status>({ kind: 'loading' })
  const [revision, setRevision] = useState(0)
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
    let active = true
    void (async () => {
      const response = await fetch(url, { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 401) {
        setStatus({ kind: 'error', message: { key: 'studio.signIn' } })
        return
      }
      if (response.status === 404) {
        setRevision(0)
        setStatus({ kind: 'ready', schema: emptyForm })
        return
      }
      if (!response.ok) {
        setStatus({ kind: 'error', message: { key: 'studio.loadFailed', detail: `${response.status}` } })
        return
      }
      const body: unknown = await response.json()
      const content = readContent(body)
      if (content === undefined) {
        setStatus({ kind: 'error', message: { key: 'studio.noContent' } })
        return
      }
      const schema = parseForm(content)
      latest.current = schema
      setRevision(typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
        ? body.revision : 0)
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
  }, [url])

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
    const response = await fetch(url, {
      method: 'PUT',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
      body: JSON.stringify({ content: JSON.stringify(bound()), expectedRevision: revision }),
    })
    if (response.status === 409) {
      setNotice({ key: 'studio.conflict' })
      return
    }
    if (!response.ok) {
      setNotice({ key: 'studio.saveFailed', detail: `${response.status}` })
      return
    }
    const body: unknown = await response.json().catch(() => undefined)
    if (typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number')
      setRevision(body.revision)
    setNotice({ key: 'studio.saved' })
  }

  async function publish() {
    setNotice(null)
    const response = await fetch(`/api/design/applications/${encodeURIComponent(application)}/publish`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
    })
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
    <section aria-label={t('studio.title')}>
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
    </section>
  )
}
