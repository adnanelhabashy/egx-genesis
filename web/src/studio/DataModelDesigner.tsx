// The Studio's Data Model screen (ADR-0009, ADR-0017, issue #175): a Creator edits an
// Entity's fields and saves them as a per-Definition Draft (#209), or a Reviewer reads it.
// The field that caused a server rejection is marked from the Problem Details path.
import { Fragment, useEffect, useRef, useState } from 'react'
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
import { StorageSwitchSection } from './StorageSwitchSection'

export interface DataModelDesignerProps {
  application: string
  entity: string
  /** The Application's id, given only when the user may request and approve a switch (#503). */
  switchApplicationId?: string
  onDeleted?: () => void
}

// The server's field types (DataModelDefinition); a type this list lacks is kept, never replaced.
type FieldType = string
type StorageMode = 'record_store' | 'managed'
type LengthProperty = 'minLength' | 'maxLength' | 'precision' | 'scale'
type BoundProperty = LengthProperty | 'min' | 'max' | 'minRows' | 'maxRows'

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
  minRows: string
  maxRows: string
  subFields: FieldRow[]
  // Properties this editor does not show (for example a string's format), saved back unchanged.
  extra: Record<string, unknown>
}

type Status =
  | { kind: 'loading' }
  | { kind: 'ready' }
  | { kind: 'error'; message: string }

const fieldTypes: FieldType[] = ['string', 'number', 'integer', 'decimal', 'boolean', 'date', 'datetime', 'localisedText', 'attachment', 'list']
// ADR-0057: sub-fields cannot be a nested list or an attachment in v1.
const subFieldTypes: FieldType[] = ['string', 'number', 'integer', 'decimal', 'boolean', 'date', 'datetime', 'localisedText']
const shownProperties = ['name', 'type', 'required', 'min', 'max', 'minLength', 'maxLength', 'precision', 'scale', 'minRows', 'maxRows', 'fields']
const emptyRow: FieldRow = {
  name: '', type: 'string', required: false, min: '', max: '', minLength: '', maxLength: '', precision: '', scale: '',
  minRows: '', maxRows: '', subFields: [], extra: {},
}
const fieldLabelKeys: Record<BoundProperty, StringKey> = {
  min: 'designer.fieldMin',
  max: 'designer.fieldMax',
  minLength: 'designer.fieldMinLength',
  maxLength: 'designer.fieldMaxLength',
  precision: 'designer.fieldPrecision',
  scale: 'designer.fieldScale',
  minRows: 'designer.fieldMinRows',
  maxRows: 'designer.fieldMaxRows',
}
const subBoundLabelKeys: Record<LengthProperty | 'min' | 'max', StringKey> = {
  min: 'designer.subFieldMin',
  max: 'designer.subFieldMax',
  minLength: 'designer.subFieldMinLength',
  maxLength: 'designer.subFieldMaxLength',
  precision: 'designer.subFieldPrecision',
  scale: 'designer.subFieldScale',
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
    minRows: text(field.minRows),
    maxRows: text(field.maxRows),
    subFields: Array.isArray(field.fields) ? field.fields.map(rowFrom) : [],
    extra: Object.fromEntries(Object.entries(field).filter(([key]) => !shownProperties.includes(key))),
  }
}

// A Draft's content is the server's Data Model shape; anything else is shown, not saved over.
function storageFrom(content: string | null): StorageMode {
  if (content === null) return 'record_store'
  try {
    const parsed: unknown = JSON.parse(content)
    return typeof parsed === 'object' && parsed !== null && 'storage' in parsed && parsed.storage === 'managed'
      ? 'managed'
      : 'record_store'
  } catch {
    return 'record_store'
  }
}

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

function fieldToJson(field: FieldRow): Record<string, unknown> {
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
  if (field.type === 'list') {
    if (field.minRows !== '') json.minRows = Number(field.minRows)
    if (field.maxRows !== '') json.maxRows = Number(field.maxRows)
    json.fields = field.subFields.map(fieldToJson)
  }
  return json
}

function toDefinition(fields: FieldRow[], storage: StorageMode): string {
  return JSON.stringify({ storage, fields: fields.map(fieldToJson) })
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

export default function DataModelDesigner({ application, entity, switchApplicationId, onDeleted }: DataModelDesignerProps) {
  const { t } = useLocale()
  const [key, setKey] = useState(entity)
  const [status, setStatus] = useState<Status>({ kind: 'loading' })
  const [fields, setFields] = useState<FieldRow[]>([])
  const [storage, setStorage] = useState<StorageMode>('record_store')
  const [revision, setRevision] = useState(0)
  const [canEdit, setCanEdit] = useState(false)
  const [saved, setSaved] = useState<string[]>([])
  const [notice, setNotice] = useState('')
  const [validation, setValidation] = useState<Record<string, string>>({})
  const [saving, setSaving] = useState(false)
  const [hasActive, setHasActive] = useState(false)
  // The loaded Entity, when its published Version uses the Record Store (#503).
  const [switchEntity, setSwitchEntity] = useState<string | null>(null)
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
    setStorage(storageFrom(content))
    setRevision(typeof body === 'object' && body !== null
      && 'revision' in body && typeof body.revision === 'number' ? body.revision : 0)
    const editable = typeof body === 'object' && body !== null && 'canEdit' in body && body.canEdit === true
    const published = await fetch(`${url(target)}/active`, { credentials: 'same-origin' }).catch(() => undefined)
    const active: unknown = published?.ok ? await published.json().catch(() => undefined) : undefined
    setHasActive(published?.ok === true)
    setSwitchEntity(typeof active === 'object' && active !== null && 'content' in active
      && typeof active.content === 'string' && storageFrom(active.content) === 'record_store' ? target : null)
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
      setStorage(storageFrom(content))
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

  function updateSub(index: number, subIndex: number, patch: Partial<FieldRow>) {
    setFields((rows) => rows.map((row, at) => at !== index ? row : {
      ...row,
      subFields: row.subFields.map((sub, subAt) => subAt !== subIndex ? sub
        : { ...sub, ...patch, extra: patch.type !== undefined && patch.type !== sub.type ? {} : sub.extra }),
    }))
  }

  function startNew() {
    setKey('')
    setFields([])
    setStorage('record_store')
    setRevision(0)
    setHasActive(false)
    setSwitchEntity(null)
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
        body: JSON.stringify({ content: toDefinition(fields, storage), expectedRevision: revision }),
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

  function pathErrorSpan(id: string, message: string | undefined) {
    return message
      ? <span id={`${id}-error`} className="mt-1 block text-xs text-destructive">{message}</span>
      : null
  }

  function errorSpan(index: number, property: string) {
    return pathErrorSpan(`field-${index}-${property}`, errorFor(index, property))
  }

  function describedBy(index: number, property: string): string | undefined {
    return errorFor(index, property) ? `field-${index}-${property}-error` : undefined
  }

  const controlClass = 'h-9 w-full rounded-lg border border-[var(--control-border)] bg-background px-2.5 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:opacity-50'
  const labelClass = 'mb-1.5 block text-xs font-medium text-muted-foreground'

  function boundInput(
    id: string, labelIndex: number, field: FieldRow, property: BoundProperty,
    errorPath: string, whole: boolean, onChange: (patch: Partial<FieldRow>) => void,
    labelKey: StringKey = fieldLabelKeys[property],
  ) {
    const message = validation[errorPath]
    return (
      <span className="block min-w-28" key={property}>
        <label className={labelClass} htmlFor={id}>{t(labelKey).replace('{i}', String(labelIndex))}</label>
        <Input className="h-9 egx-tabular" id={id} type="number" min={whole ? 0 : undefined} step={whole ? 1 : undefined}
          max={property === 'maxRows' ? 500 : undefined}
          value={field[property]} disabled={!canEdit}
          aria-invalid={message ? true : undefined}
          aria-describedby={message ? `${id}-error` : undefined}
          onChange={(event) => onChange({ [property]: event.target.value } as Partial<FieldRow>)} />
        {pathErrorSpan(id, message)}
      </span>
    )
  }

  function typeConstraints(
    idPrefix: string, labelIndex: number, field: FieldRow, errorPrefix: string,
    onChange: (patch: Partial<FieldRow>) => void, isSubField = false,
  ) {
    const bound = (property: LengthProperty | 'min' | 'max', whole: boolean) =>
      boundInput(`${idPrefix}-${property}`, labelIndex, field, property, `${errorPrefix}.${property}`, whole, onChange,
        isSubField ? subBoundLabelKeys[property] : fieldLabelKeys[property])
    return (
      <>
        {(field.type === 'number' || field.type === 'integer') && (
          <>{bound('min', false)}{bound('max', false)}</>
        )}
        {field.type === 'string' && (
          <>{bound('minLength', true)}{bound('maxLength', true)}</>
        )}
        {field.type === 'decimal' && (
          <>{bound('precision', true)}{bound('scale', true)}</>
        )}
      </>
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
              <select className={controlClass} value={storage} disabled={!canEdit}
                onChange={(event) => setStorage(event.target.value as StorageMode)}>
                <option value="record_store">{t('designer.recordStore')}</option>
                <option value="managed">{t('designer.managedTable')}</option>
              </select>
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

      {switchApplicationId && switchEntity !== null && (
        <StorageSwitchSection key={switchEntity} application={application}
          applicationId={switchApplicationId} entity={switchEntity} />
      )}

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
                      <Fragment key={index}>
                        <TableRow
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
                              {typeConstraints(`field-${index}`, index + 1, field, `fields[${index}]`, (patch) => update(index, patch))}
                              {field.type === 'list' && (
                                <>
                                  {boundInput(`field-${index}-minRows`, index + 1, field, 'minRows', `fields[${index}].minRows`, true, (patch) => update(index, patch))}
                                  {boundInput(`field-${index}-maxRows`, index + 1, field, 'maxRows', `fields[${index}].maxRows`, true, (patch) => update(index, patch))}
                                </>
                              )}
                            </div>
                            {field.type === 'list' && pathErrorSpan(`field-${index}-fields`, validation[`fields[${index}].fields`])}
                          </TableCell>
                        </TableRow>
                        {field.type === 'list' && (
                          <TableRow className="hover:bg-transparent">
                            <TableCell colSpan={4} className="bg-muted/30 ps-6 pe-4">
                              <fieldset className="space-y-3" disabled={!canEdit}>
                                <legend className="text-xs font-semibold text-muted-foreground">{t('designer.subFields')}</legend>
                                {field.subFields.map((sub, subIndex) => {
                                  const subPrefix = `field-${index}-sub-${subIndex}`
                                  const subErrorPrefix = `fields[${index}].fields[${subIndex}]`
                                  const subError = (property: string) => validation[`${subErrorPrefix}.${property}`]
                                  return (
                                    <div key={subIndex} className="flex flex-wrap items-end gap-3 rounded-lg border border-border bg-background p-3">
                                      <span className="min-w-36 flex-1">
                                        <label className={labelClass} htmlFor={`${subPrefix}-name`}>{t('designer.subFieldName').replace('{i}', String(subIndex + 1))}</label>
                                        <Input id={`${subPrefix}-name`} value={sub.name} disabled={!canEdit} className="font-mono text-sm"
                                          aria-invalid={subError('name') ? true : undefined}
                                          aria-describedby={subError('name') ? `${subPrefix}-name-error` : undefined}
                                          onChange={(event) => updateSub(index, subIndex, { name: event.target.value })} />
                                        {pathErrorSpan(`${subPrefix}-name`, subError('name'))}
                                      </span>
                                      <span className="min-w-36">
                                        <label className={labelClass} htmlFor={`${subPrefix}-type`}>{t('designer.subFieldType').replace('{i}', String(subIndex + 1))}</label>
                                        <select className={controlClass} id={`${subPrefix}-type`} value={sub.type} disabled={!canEdit}
                                          aria-invalid={subError('type') ? true : undefined}
                                          aria-describedby={subError('type') ? `${subPrefix}-type-error` : undefined}
                                          onChange={(event) => updateSub(index, subIndex, { type: event.target.value })}>
                                          {(subFieldTypes.includes(sub.type) ? subFieldTypes : [...subFieldTypes, sub.type])
                                            .map((type) => <option key={type} value={type}>{type}</option>)}
                                        </select>
                                        {pathErrorSpan(`${subPrefix}-type`, subError('type'))}
                                      </span>
                                      <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium" htmlFor={`${subPrefix}-required`}>
                                        <input id={`${subPrefix}-required`} className="size-4 accent-primary" type="checkbox" checked={sub.required} disabled={!canEdit}
                                          onChange={(event) => updateSub(index, subIndex, { required: event.target.checked })} />
                                        {t('designer.subFieldRequired').replace('{i}', String(subIndex + 1))}
                                      </label>
                                      {typeConstraints(subPrefix, subIndex + 1, sub, subErrorPrefix, (patch) => updateSub(index, subIndex, patch), true)}
                                      <Button type="button" size="sm" variant="ghost" disabled={!canEdit}
                                        aria-label={t('designer.removeSubField').replace('{i}', String(subIndex + 1))}
                                        onClick={() => update(index, { subFields: field.subFields.filter((_, subAt) => subAt !== subIndex) })}>
                                        <Trash2Icon className="size-4" aria-hidden="true" />
                                      </Button>
                                    </div>
                                  )
                                })}
                                <Button type="button" size="sm" variant="outline" disabled={!canEdit}
                                  onClick={() => update(index, { subFields: [...field.subFields, emptyRow] })}>
                                  <PlusIcon className="size-4" aria-hidden="true" />
                                  <span>{t('designer.addSubField')}</span>
                                </Button>
                              </fieldset>
                            </TableCell>
                          </TableRow>
                        )}
                      </Fragment>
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
