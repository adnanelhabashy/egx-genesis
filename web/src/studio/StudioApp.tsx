// The Studio's Form editor (ADR-0003, ADR-0025): a Creator loads the Form Definition's Draft,
// builds the Form visually and saves it with its expected revision (#209); a Reviewer publishes
// it on the Review screen (#216). The shell supplies the Application,
// Definition key and LanguageSwitch.
import { useEffect, useMemo, useRef, useState } from 'react'
import { SaveIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import FormBuilder from '../forms/FormBuilder'
import { enabledPluginComponents } from '../forms/pluginComponents'
import { formFields, isFormSchema, type FormFieldInfo, type FormSchema } from '../forms/schema'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { readRuleSet, type RuleDefinition } from '../rules/definition'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { useUnsavedWarning } from './definitionDraft'
import RuleEditor from './RuleEditor'

export interface StudioAppProps {
  application: string
  definitionKey: string
  onDirtyChange?: (dirty: boolean) => void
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

export default function StudioApp({ application, definitionKey, onDirtyChange }: StudioAppProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/Form/${encodeURIComponent(definitionKey)}`
  const [status, setStatus] = useState<Status>({ kind: 'loading' })
  const [revision, setRevision] = useState(0)
  const [notice, setNotice] = useState<Notice | null>(null)
  const [entity, setEntity] = useState('')
  const [rules, setRules] = useState<RuleDefinition[]>([])
  const [fields, setFields] = useState<FormFieldInfo[]>([])
  const [rulesInvalid, setRulesInvalid] = useState(false)
  const [saving, setSaving] = useState(false)
  const [enabledPlugins, setEnabledPlugins] = useState<readonly string[]>([])
  const latest = useRef<FormSchema>(emptyForm)
  // Form.io changes its schema object in place, so edits are found by comparing texts (#555).
  const [components, setComponents] = useState('')
  const current = JSON.stringify([components, entity.trim(), rules])
  const [savedSnapshot, setSavedSnapshot] = useState(current)
  useUnsavedWarning(status.kind === 'ready' && current !== savedSnapshot, onDirtyChange)
  const builderDocument = useMemo(() => {
    if (status.kind !== 'ready') return emptyForm
    const { rules: _, ...rest } = status.schema
    return rest
  }, [status])

  useEffect(() => {
    let active = true
    void (async () => {
      const [response, plugins] = await Promise.all([
        fetch(url, { credentials: 'same-origin' }),
        enabledPluginComponents(application),
      ])
      if (!active) return
      setEnabledPlugins(plugins)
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
      const loadedEntity = typeof schema.entity === 'string' ? schema.entity : ''
      setEntity(loadedEntity)
      const loadedRules = readRuleSet(schema)
      setSavedSnapshot(JSON.stringify(['', loadedEntity.trim(), loadedRules ?? []]))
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
  }, [url, application])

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
    setSaving(true)
    const sent = current
    try {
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
      setSavedSnapshot(sent)
      setNotice({ key: 'studio.saved' })
    } finally {
      setSaving(false)
    }
  }

  return (
    <section aria-label={t('studio.title')} className="space-y-5">
      <Card>
        <CardContent className="flex flex-wrap items-end justify-between gap-4 pt-6">
          <label className="min-w-64 flex-1 space-y-1.5 text-sm font-medium">
            <span className="block">{t('studio.entity')}</span>
            <Input
              value={entity}
              onChange={(event) => setEntity(event.target.value)}
              placeholder="Disclosure"
              disabled={status.kind !== 'ready'}
            />
          </label>
          <Badge variant="outline" className="h-9 px-3 egx-tabular">
            {t('studio.draftRevision').replace('{revision}', String(revision))}
          </Badge>
        </CardContent>
      </Card>
      {notice && (
        <Alert variant={notice.key === 'studio.saved' ? 'success' : 'destructive'}>
          <AlertDescription role="status" aria-live="polite">
            {t(notice.key)}{notice.detail ? ` (${notice.detail})` : ''}
          </AlertDescription>
        </Alert>
      )}
      {status.kind === 'loading' && (
        <div role="status" aria-label={t('common.loading')} className="space-y-3">
          <p className="text-sm text-muted-foreground">{t('common.loading')}</p>
          <Skeleton aria-hidden="true" className="h-64 w-full" />
        </div>
      )}
      {status.kind === 'error' && (
        <Alert variant="destructive">
          <AlertDescription>
            {t(status.message.key)}{status.message.detail ? ` (${status.message.detail})` : ''}
          </AlertDescription>
        </Alert>
      )}
      {status.kind === 'ready' && (
        <>
          <Card className="overflow-hidden">
            <CardContent className="pt-6">
              <FormBuilder schema={builderDocument} enabledComponents={enabledPlugins} onLoaded={(schema) => {
                const text = JSON.stringify(schema)
                setComponents(text)
                // Keeps an Entity or a Rule edited before the builder was ready an unsaved edit.
                setSavedSnapshot((saved) => JSON.stringify([text, ...(JSON.parse(saved) as unknown[]).slice(1)]))
              }} onChange={(schema) => {
                latest.current = schema
                setComponents(JSON.stringify(schema))
                setFields(formFields(schema.components))
              }} />
            </CardContent>
          </Card>
          <RuleEditor rules={rules} fields={fields} onChange={setRules} />
        </>
      )}
      <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-md">
        <p className="text-xs text-muted-foreground">{t('studio.unsavedHint')}</p>
        <Button type="button" onClick={save} disabled={status.kind !== 'ready' || saving} loading={saving}>
          <SaveIcon className="size-4" aria-hidden="true" />
          <span>{t('studio.saveDraft')}</span>
        </Button>
      </div>
    </section>
  )
}
