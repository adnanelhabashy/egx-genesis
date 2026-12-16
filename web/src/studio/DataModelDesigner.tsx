// The Studio's Data Model screen (ADR-0009, ADR-0017, issue #175): a Creator edits an
// Entity's fields and saves them as a per-Definition Draft (#209), or a Reviewer reads it.
// The field that caused a server rejection is marked from the Problem Details path.
import { useEffect, useRef, useState } from 'react'
import { DatabaseIcon, PlusIcon, RotateCcwIcon, SaveIcon, Trash2Icon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { cn } from '../ui/lib/utils'
import { DeleteDraftDialog, type DraftActionMode } from './DeleteDraftDialog'

export interface DataModelDesignerProps {
  application: string
  entity: string
  onDeleted?: () => void
}

// The server's field types (DataModelDefinition); a type this list lacks is kept, never replaced.
type FieldType = string
type LengthProperty = 'minLength' | 'maxLength' | 'precision' | 'scale'

interface FieldRow {
  name: string
  type: FieldType
  required: boolean
  min: string
  max: string
  minLength: string
  maxLength: string
  precision: string
  scale: string
  // Properties this editor does not show (for example a string's format), saved back unchanged.
  extra: Record<string, unknown>
}

type Status =
  | { kind: 'loading' }
  | { kind: 'ready' }
  | { kind: 'error'; message: string }

const fieldTypes: FieldType[] = ['string', 'number', 'integer', 'decimal', 'boolean', 'date', 'datetime', 'localisedText']
const shownProperties = ['name', 'type', 'required', 'min', 'max', 'minLength', 'maxLength', 'precision', 'scale']
const emptyRow: FieldRow = {
  name: '', type: 'string', required: false, min: '', max: '', minLength: '', maxLength: '', precision: '', scale: '', extra: {},
}
const fieldLabelKeys: Record<string, StringKey> = {
  name: 'designer.fieldName',
  type: 'designer.fieldType',
  required: 'designer.fieldRequired',
  min: 'designer.fieldMin',
  max: 'designer.fieldMax',
  minLength: 'designer.fieldMinLength',
  maxLength: 'designer.fieldMaxLength',
  precision: 'designer.fieldPrecision',
  scale: 'designer.fieldScale',
}

function text(value: unknown): string {
  return value === undefined || value === null ? '' : String(value)
}

function rowFrom(value: unknown): FieldRow {
  const field = typeof value === 'object' && value !== null ? value as Record<string, unknown> : {}
  return {
    name: typeof field.name === 'string' ? field.name : '',
    type: typeof field.type === 'string' ? field.type : 'string',
    required: field.required === true,
    min: text(field.min),
    max: text(field.max),
    minLength: text(field.minLength),
    maxLength: text(field.maxLength),
    precision: text(field.precision),
    scale: text(field.scale),
    extra: Object.fromEntries(Object.entries(field).filter(([key]) => !shownProperties.includes(key))),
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
      const json: Record<string, unknown> = { ...field.extra, name: field.name, type: field.type, required: field.required }
      if (field.type === 'number' || field.type === 'integer') {
        if (field.min !== '') json.min = Number(field.min)
        if (field.max !== '') json.max = Number(field.max)
      }
      if (field.type === 'string') {
        if (field.minLength !== '') json.minLength = Number(field.minLength)
        if (field.maxLength !== '') json.maxLength = Number(field.maxLength)
      }
      if (field.type === 'decimal') {
        if (field.precision !== '') json.precision = Number(field.precision)
        if (field.scale !== '') json.scale = Number(field.scale)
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

export default function DataModelDesigner({ application, entity, onDeleted }: DataModelDesignerProps) {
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
  const [hasActive, setHasActive] = useState(false)
  const [pendingAction, setPendingAction] = useState<DraftActionMode | null>(null)
  const actionButtonRef = useRef<HTMLButtonElement | null>(null)

  const url = (target: string) =>
    `/api/design/applications/${encodeURIComponent(application)}/definitions/DataModel/${encodeURIComponent(target)}`

  async function load(target: string) {
    const response = await fetch(url(target), { credentials: 'same-origin' })
    setKey(target)
    setValidation({})
    setNotice('')
    if (response.status === 403) {
      setStatus({ kind: 'error', message: t('designer.forbidden') })
      return
    }
    if (response.status === 401) {
      setStatus({ kind: 'error', message: t('designer.signIn') })
      return
    }
    if (!response.ok && response.status !== 404) {
      setStatus({ kind: 'error', message: `${t('designer.loadFailed')} (${response.status}).` })
      return
    }
    const body: unknown = response.status === 404
      ? { content: null, revision: 0, canEdit: true }
      : await response.json()
    const content = typeof body === 'object' && body !== null
      && 'content' in body && typeof body.content === 'string' ? body.content : null
    const rows = rowsFrom(content)
    if (rows === null) {
      setStatus({ kind: 'error', message: t('designer.invalidDraft') })
      return
    }
    setFields(rows)
    setRevision(typeof body === 'object' && body !== null
      && 'revision' in body && typeof body.revision === 'number' ? body.revision : 0)
    const editable = typeof body === 'object' && body !== null && 'canEdit' in body && body.canEdit === true
    const published = editable ? await fetch(`${url(target)}/active`, { credentials: 'same-origin' }).catch(() => undefined) : undefined
    setHasActive(published?.ok === true)
    setCanEdit(editable)
    setStatus({ kind: 'ready' })
  }

  // #214 Discard: the active Version becomes the Draft again, through the same revision check.
  async function discard() {
    setNotice('')
    setValidation({})
    setSaving(true)
    try {
      const published = await fetch(`${url(key)}/active`, { credentials: 'same-origin' })
      const body: unknown = published.ok ? await published.json() : undefined
      const content = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
        ? body.content : null
      const rows = rowsFrom(content)
      if (content === null || rows === null) {
        setHasActive(false)
        return
      }
      const response = await fetch(url(key), {
        method: 'PUT',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ content, expectedRevision: revision }),
      })
      if (response.status === 409) {
        setNotice(t('designer.conflict'))
        return
      }
      if (!response.ok) {
        setNotice(`${t('studio.saveFailed')} (${response.status})`)
        return
      }
      const saved: unknown = await response.json()
      if (typeof saved === 'object' && saved !== null && 'revision' in saved && typeof saved.revision === 'number')
        setRevision(saved.revision)
      setFields(rows)
      setNotice(t('studio.saved'))
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  async function deleteDraft() {
    const target = key.trim()
    if (!target) return
    setNotice('')
    setValidation({})
    setSaving(true)
    try {
      const response = await fetch(url(target), {
        method: 'DELETE',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (response.status === 404) {
        const body: unknown = await response.json().catch(() => undefined)
        const errorCode = typeof body === 'object' && body !== null && 'error' in body ? body.error : undefined
        setNotice(errorCode === 'unknown_application' ? `${t('studio.deleteFailed')} (404)` : t('studio.noDraft'))
        return
      }
      if (!response.ok) {
        setNotice(`${t('studio.deleteFailed')} (${response.status})`)
        return
      }
      setSaved((keys) => keys.filter((name) => name !== target))
      setNotice(t('studio.deleteSuccess'))
      onDeleted?.()
    } catch {
      setNotice(t('studio.deleteFailed'))
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  useEffect(() => {
    // The URL names the first Data Model; picking another one goes through load(). Its
    // setStates run after the await, so the effect syncs with the network, not with render.
    // oxlint-disable-next-line react/set-state-in-effect
    void load(entity).catch((error: unknown) => setStatus({ kind: 'error', message: String(error) }))
    // oxlint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  function update(index: number, patch: Partial<FieldRow>) {
    // A new type drops the hidden properties that belonged to the old one.
    setFields((rows) => rows.map((row, at) => at !== index ? row
      : { ...row, ...patch, extra: patch.type !== undefined && patch.type !== row.type ? {} : row.extra }))
  }

  function startNew() {
    setKey('')
    setFields([])
    setRevision(0)
    setHasActive(false)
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
        setNotice(t('designer.forbidden'))
        return
      }
      if (response.status === 409) {
        setNotice(t('designer.conflict'))
        return
      }
      if (response.status === 400) {
        const errors = firstErrors(await response.json().catch(() => undefined))
        if (errors !== null) {
          setValidation(errors)
          return
        }
        setNotice(`${t('studio.saveFailed')} (400)`)
        return
      }
      if (!response.ok) {
        setNotice(`${t('studio.saveFailed')} (${response.status})`)
        return
      }
      const body: unknown = await response.json()
      if (typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number')
        setRevision(body.revision)
      setNotice(t('studio.saved'))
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
      ? <span id={`field-${index}-${property}-error`} className="mt-1 block text-xs text-destructive">{message}</span>
      : null
  }

  function describedBy(index: number, property: string): string | undefined {
    return errorFor(index, property) ? `field-${index}-${property}-error` : undefined
  }

  const controlClass = 'h-9 w-full rounded-lg border border-[var(--control-border)] bg-background px-2.5 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:opacity-50'
  const labelClass = 'mb-1.5 block text-xs font-medium text-muted-foreground'

  function constraint(index: number, property: LengthProperty | 'min' | 'max', whole: boolean) {
    return (
      <span className="block min-w-28">
        <label className={labelClass} htmlFor={`field-${index}-${property}`}>{t(fieldLabelKeys[property]).replace('{i}', String(index + 1))}</label>
        <Input className="h-9 egx-tabular" id={`field-${index}-${property}`} type="number" min={whole ? 0 : undefined} step={whole ? 1 : undefined}
          value={fields[index][property]} disabled={!canEdit}
          aria-invalid={errorFor(index, property) ? true : undefined}
          aria-describedby={describedBy(index, property)}
          onChange={(event) => update(index, { [property]: event.target.value } as Partial<FieldRow>)} />
        {errorSpan(index, property)}
      </span>
    )
  }

  return (
    <section aria-labelledby="data-model-title" className="space-y-6">
      <PageHeader
        title={t('designer.title')}
        headingId="data-model-title"
        eyebrow={application ? `${t('studio.application')}: ${application}` : t('studio.noApplication')}
        description={t('designer.description')}
        actions={(
          <Badge variant="outline" className="h-9 px-3 egx-tabular">
            {t('studio.draftRevision').replace('{revision}', String(revision))}
          </Badge>
        )}
      />

      <Card>
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
          <CardTitle className="flex items-center gap-2 text-base font-semibold">
            <DatabaseIcon className="size-4 text-primary" aria-hidden="true" />
            <span>{t('designer.nav')}</span>
          </CardTitle>
          {canEdit && <Button type="button" size="sm" variant="outline" onClick={startNew}>{t('designer.new')}</Button>}
        </CardHeader>
        <CardContent>
          <nav aria-label={t('designer.nav')}>
            {saved.length === 0
              ? <p className="text-sm text-muted-foreground">{t('designer.empty')}</p>
              : <ul className="flex flex-wrap gap-2">{saved.map((name) => (
                  <li key={name}><Button size="sm" variant={name === key ? 'default' : 'outline'} type="button" onClick={() => void load(name)}>{name}</Button></li>
                ))}</ul>}
          </nav>
        </CardContent>
      </Card>

      <Card>
        <CardContent className="space-y-4 pt-6">
          <div className="grid gap-4 sm:grid-cols-2">
            <label className="text-sm font-medium">
              <span className="mb-1.5 block text-sm font-medium">{t('designer.entityName')}</span>
              <input className={controlClass} value={key} disabled={!canEdit}
                onChange={(event) => setKey(event.target.value)} />
            </label>
            <label className="text-sm font-medium">
              <span className="mb-1.5 block text-sm font-medium">{t('designer.storageMode')}</span>
              <input className={controlClass} value={t('designer.recordStore')} readOnly disabled />
            </label>
          </div>
          {notice && (
            <Alert variant={notice === t('studio.saved') || notice === t('studio.deleteSuccess') ? 'success' : 'destructive'}>
              <AlertDescription role="status" aria-live="polite">{notice}</AlertDescription>
            </Alert>
          )}
          {saving && <p className="text-sm text-muted-foreground">{t('designer.saving')}</p>}
          {status.kind === 'loading' && (
            <div role="status" aria-label={t('common.loading')} className="space-y-2.5">
              <p className="text-sm text-muted-foreground">{t('common.loading')}</p>
              <Skeleton aria-hidden="true" className="h-24 w-full" />
            </div>
          )}
          {status.kind === 'error' && <Alert variant="destructive"><AlertDescription>{status.message}</AlertDescription></Alert>}
          {status.kind === 'ready' && !canEdit && <Alert><AlertDescription>{t('designer.readOnly')}</AlertDescription></Alert>}
          {validation.content && <Alert variant="destructive"><AlertDescription>{validation.content}</AlertDescription></Alert>}
        </CardContent>
      </Card>

      <Card>
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
          <CardTitle className="flex items-center gap-2 text-base font-semibold">
            <span>{t('designer.nameColumn')}</span>
            <Badge variant="gold" className="egx-tabular">{fields.length}</Badge>
          </CardTitle>
          <Button
            variant="outline"
            size="sm"
            type="button"
            disabled={!canEdit}
            onClick={() => setFields((rows) => [...rows, emptyRow])}
          >
            <PlusIcon className="size-4" aria-hidden="true" />
            <span>{t('designer.addField')}</span>
          </Button>
        </CardHeader>
        {status.kind === 'ready' && (
          <CardContent className="pt-0">
            {fields.length === 0 ? (
              <EmptyState
                icon={<DatabaseIcon className="size-6" aria-hidden="true" />}
                title={t('designer.emptyFields')}
              />
            ) : (
              <Table>
                <TableHeader>
                  <TableRow><TableHead>{t('designer.nameColumn')}</TableHead><TableHead>{t('designer.typeColumn')}</TableHead><TableHead>{t('designer.requiredColumn')}</TableHead><TableHead>{t('designer.constraintsColumn')}</TableHead></TableRow>
                </TableHeader>
                <TableBody>
                  {fields.map((field, index) => {
                    const rowInvalid = Object.keys(validation).some((path) => path.startsWith(`fields[${index}].`))
                    return (
                      <TableRow
                        key={index}
                        data-invalid={rowInvalid ? 'true' : undefined}
                        className={cn(rowInvalid && 'bg-[var(--danger-soft)]/50')}
                      >
                        <TableCell>
                          <label className={labelClass} htmlFor={`field-${index}-name`}>{t('designer.fieldName').replace('{i}', String(index + 1))}</label>
                          <Input id={`field-${index}-name`} value={field.name} disabled={!canEdit}
                            className="font-mono text-sm"
                            aria-invalid={errorFor(index, 'name') ? true : undefined}
                            aria-describedby={describedBy(index, 'name')}
                            onChange={(event) => update(index, { name: event.target.value })} />
                          {errorSpan(index, 'name')}
                        </TableCell>
                        <TableCell>
                          <label className={labelClass} htmlFor={`field-${index}-type`}>{t('designer.fieldType').replace('{i}', String(index + 1))}</label>
                          <select className={controlClass} id={`field-${index}-type`} value={field.type} disabled={!canEdit}
                            aria-invalid={errorFor(index, 'type') ? true : undefined}
                            aria-describedby={describedBy(index, 'type')}
                            onChange={(event) => update(index, { type: event.target.value as FieldType })}>
                            {(fieldTypes.includes(field.type) ? fieldTypes : [...fieldTypes, field.type])
                              .map((type) => <option key={type} value={type}>{type}</option>)}
                          </select>
                          {errorSpan(index, 'type')}
                        </TableCell>
                        <TableCell>
                          <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium" htmlFor={`field-${index}-required`}>
                            <input id={`field-${index}-required`} className="size-4 accent-primary" type="checkbox" checked={field.required} disabled={!canEdit}
                              onChange={(event) => update(index, { required: event.target.checked })} />
                            {t('designer.fieldRequired').replace('{i}', String(index + 1))}
                          </label>
                        </TableCell>
                        <TableCell>
                          <div className="flex flex-wrap items-end gap-3">
                            {(field.type === 'number' || field.type === 'integer') && (
                              <>{constraint(index, 'min', false)}{constraint(index, 'max', false)}</>
                            )}
                            {field.type === 'string' && (
                              <>{constraint(index, 'minLength', true)}{constraint(index, 'maxLength', true)}</>
                            )}
                            {field.type === 'decimal' && (
                              <>{constraint(index, 'precision', true)}{constraint(index, 'scale', true)}</>
                            )}
                          </div>
                        </TableCell>
                      </TableRow>
                    )
                  })}
                </TableBody>
              </Table>
            )}
          </CardContent>
        )}
      </Card>

      {canEdit && (
        <>
          <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-md">
            <p className="text-xs text-muted-foreground">{t('studio.unsavedHint')}</p>
            <div className="flex flex-wrap items-center gap-2">
              {hasActive ? (
                <Button ref={actionButtonRef} variant="outline" type="button" onClick={() => setPendingAction('discard')} disabled={saving}>
                  <RotateCcwIcon className="size-4" aria-hidden="true" />
                  <span>{t('studio.discard')}</span>
                </Button>
              ) : (
                <Button ref={actionButtonRef} variant="destructive" type="button" onClick={() => setPendingAction('delete')} disabled={saving || key.trim() === ''}>
                  <Trash2Icon className="size-4" aria-hidden="true" />
                  <span>{t('studio.deleteDraft')}</span>
                </Button>
              )}
              <Button type="button" onClick={() => void save()} disabled={saving || key.trim() === ''} loading={saving}>
                <SaveIcon className="size-4" aria-hidden="true" />
                <span>{t('studio.saveDraft')}</span>
              </Button>
            </div>
          </div>
          <DeleteDraftDialog
            open={pendingAction !== null}
            mode={pendingAction ?? 'delete'}
            definitionLabel={key.trim() ? `DataModel · ${key.trim()}` : undefined}
            busy={saving}
            triggerRef={actionButtonRef}
            onOpenChange={(open) => {
              if (!open && !saving) setPendingAction(null)
            }}
            onConfirm={() => {
              void (pendingAction === 'discard' ? discard() : deleteDraft())
            }}
          />
        </>
      )}
    </section>
  )
}
