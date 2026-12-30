import { ChoiceSelect } from './ChoiceSelect'
import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  ArrowRightIcon, CalendarClockIcon, CheckIcon, ChevronDownIcon, CodeIcon,
  CopyIcon, PlayCircleIcon, SaveIcon, SparklesIcon, Trash2Icon, Undo2Icon,
} from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import { cn } from '../ui/lib/utils'
import { DeleteDraftDialog } from './DeleteDraftDialog'
import { findFieldError, listAppDefinitions, useDefinitionDraft, type AppDefinitionSummary } from './definitionDraft'

export interface EntryPointEditorProps {
  application: string
  definitionKey: string
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

type ScheduleMode = 'onDemand' | 'daily' | 'weekly' | 'monthly' | 'advanced'

interface ScheduleState {
  mode: ScheduleMode
  time: string
  days: number[]
  dayOfMonth: number
  rawCron: string
}

interface EntryPointState {
  formKey: string
  workflowKey: string
  recordEntity: string
  schedule: ScheduleState
}

const controlClass = cn(
  'h-10 max-md:min-h-11 rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground',
  'shadow-[var(--shadow-xs)] transition-[border-color,box-shadow] duration-150 outline-none',
  'focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:cursor-not-allowed disabled:opacity-50',
)

const DEFAULT_TIME = '08:00'
const DAY_KEYS = [
  'entryPoint.day.0', 'entryPoint.day.1', 'entryPoint.day.2', 'entryPoint.day.3',
  'entryPoint.day.4', 'entryPoint.day.5', 'entryPoint.day.6',
] as const

const pad2 = (value: number) => String(value).padStart(2, '0')

function parseTime(time: string): { hour: number; minute: number } {
  const match = /^(\d{1,2}):(\d{2})$/.exec(time.trim())
  if (!match) return { hour: 8, minute: 0 }
  return {
    hour: Math.min(23, Math.max(0, Number(match[1]))),
    minute: Math.min(59, Math.max(0, Number(match[2]))),
  }
}

function cronToSchedule(cron: string | undefined): ScheduleState {
  if (cron === undefined) return { mode: 'onDemand', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: '' }
  const parts = cron.trim().split(' ')
  if (parts.length !== 5) return { mode: 'advanced', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: cron }
  const [minStr, hourStr, domStr, monthStr, dowStr] = parts
  if (!/^\d{1,2}$/.test(minStr) || !/^\d{1,2}$/.test(hourStr) || monthStr !== '*') {
    return { mode: 'advanced', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: cron }
  }
  const minute = Number(minStr)
  const hour = Number(hourStr)
  if (minute < 0 || minute > 59 || hour < 0 || hour > 23) {
    return { mode: 'advanced', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: cron }
  }
  const time = `${pad2(hour)}:${pad2(minute)}`
  if (domStr === '*' && dowStr === '*') return { mode: 'daily', time, days: [1], dayOfMonth: 1, rawCron: cron }
  if (domStr === '*' && /^[0-7](,[0-7])*$/.test(dowStr)) {
    const days = Array.from(new Set(dowStr.split(',').map((d) => (d === '7' ? 0 : Number(d))))).sort((a, b) => a - b)
    if (days.length > 0) return { mode: 'weekly', time, days, dayOfMonth: 1, rawCron: cron }
  }
  if (/^\d{1,2}$/.test(domStr) && dowStr === '*') {
    const dayOfMonth = Number(domStr)
    if (dayOfMonth >= 1 && dayOfMonth <= 31) return { mode: 'monthly', time, days: [1], dayOfMonth, rawCron: cron }
  }
  return { mode: 'advanced', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: cron }
}

function scheduleToCron(schedule: ScheduleState): string | undefined {
  if (schedule.mode === 'onDemand') return undefined
  if (schedule.mode === 'advanced') return schedule.rawCron
  const { hour, minute } = parseTime(schedule.time)
  if (schedule.mode === 'daily') return `${minute} ${hour} * * *`
  if (schedule.mode === 'weekly') {
    const days = [...schedule.days].sort((a, b) => a - b)
    return `${minute} ${hour} * * ${days.length > 0 ? days.join(',') : '1'}`
  }
  const dom = Math.min(31, Math.max(1, Math.trunc(schedule.dayOfMonth) || 1))
  return `${minute} ${hour} ${dom} * *`
}

function serializeEntryPoint(state: EntryPointState): string {
  const cron = scheduleToCron(state.schedule)
  const doc: { formKey: string; workflowKey: string; recordEntity: string; cron?: string } = {
    formKey: state.formKey,
    workflowKey: state.workflowKey,
    recordEntity: state.recordEntity,
  }
  if (cron !== undefined) doc.cron = cron
  return JSON.stringify(doc, null, 2)
}

interface SearchableSelectorProps {
  id: string
  label: string
  value: string
  options: readonly string[]
  disabled: boolean
  error?: string
  placeholder: string
  searchPlaceholder: string
  noMatchesLabel: string
  missingLabel: (key: string) => string
  onChange: (next: string) => void
}

function SearchableSelector({
  id, label, value, options, disabled, error, placeholder, searchPlaceholder, noMatchesLabel, missingLabel, onChange,
}: SearchableSelectorProps) {
  const [open, setOpen] = useState(false)
  const [query, setQuery] = useState('')
  const containerRef = useRef<HTMLDivElement | null>(null)
  const searchRef = useRef<HTMLInputElement | null>(null)
  const listboxId = useId()
  const isMissing = value !== '' && !options.includes(value)

  useEffect(() => {
    if (!open) return
    searchRef.current?.focus()
    const onPointerDown = (event: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) setOpen(false)
    }
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setOpen(false)
    }
    document.addEventListener('mousedown', onPointerDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onPointerDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open])

  const filtered = useMemo(() => {
    const trimmed = query.trim().toLowerCase()
    const list = isMissing ? [value, ...options] : [...options]
    return trimmed ? list.filter((opt) => opt.toLowerCase().includes(trimmed)) : list
  }, [isMissing, options, query, value])

  return (
    <div ref={containerRef} className="relative inline-flex max-w-full flex-col gap-1 align-middle">
      <div className="flex flex-wrap items-center gap-2">
        <button
          id={id} type="button" role="combobox" disabled={disabled} aria-expanded={open}
          aria-controls={listboxId} aria-invalid={Boolean(error)} aria-label={label}
          onClick={() => { setQuery(''); setOpen((c) => !c) }}
          className={cn(
            controlClass, 'inline-flex min-w-44 max-w-full items-center justify-between gap-2 text-start font-medium',
            value === '' && 'font-normal text-muted-foreground', error && 'border-destructive',
          )}
        >
          <span className="truncate">{value || placeholder}</span>
          <ChevronDownIcon className="size-4 shrink-0 opacity-65" aria-hidden="true" />
        </button>
        {isMissing && <StatusBadge tone="warning">{missingLabel(value)}</StatusBadge>}
      </div>

      {open && (
        <div className="absolute top-full start-0 z-30 mt-1.5 w-72 max-w-[calc(100vw-3rem)] rounded-xl border border-border bg-popover p-2 text-popover-foreground shadow-[var(--shadow-elevated)]">
          <Input
            ref={searchRef} value={query} onChange={(e) => setQuery(e.target.value)}
            placeholder={searchPlaceholder} aria-label={`${label} — ${searchPlaceholder}`} className="mb-1.5 h-9"
          />
          <div id={listboxId} role="listbox" aria-label={label} className="max-h-52 space-y-0.5 overflow-y-auto">
            {filtered.length === 0 ? (
              <p className="px-2.5 py-2 text-xs text-muted-foreground">{noMatchesLabel}</p>
            ) : filtered.map((option) => {
              const selected = option === value
              return (
                <button
                  key={option} type="button" role="option" aria-selected={selected}
                  onClick={() => { onChange(option); setOpen(false); setQuery('') }}
                  className={cn(
                    'flex w-full items-center justify-between gap-2 rounded-lg px-2.5 py-2 text-start text-sm transition-colors',
                    selected ? 'bg-[var(--primary-soft)] font-semibold text-primary' : 'hover:bg-accent hover:text-accent-foreground',
                  )}
                >
                  <span className="truncate">{option}</span>
                  {!options.includes(option) && <Badge variant="outline" className="shrink-0 text-[0.6875rem]">!</Badge>}
                </button>
              )
            })}
          </div>
        </div>
      )}
      {error && <p className="text-xs font-medium text-destructive">{error}</p>}
    </div>
  )
}

export function EntryPointEditor({
  application, definitionKey, onSaved, onDeleted, onDirtyChange,
}: EntryPointEditorProps) {
  const { t, locale } = useLocale()
  const [state, setState] = useState<EntryPointState>({
    formKey: '', workflowKey: '', recordEntity: '',
    schedule: { mode: 'onDemand', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: '' },
  })
  const [definitions, setDefinitions] = useState<AppDefinitionSummary[]>([])
  const [deleteOpen, setDeleteOpen] = useState(false)
  const [copied, setCopied] = useState(false)
  const deleteTriggerRef = useRef<HTMLButtonElement | null>(null)

  const onApplyContent = useCallback((rawContent: string | null): string | null => {
    if (rawContent === null) {
      const fresh: EntryPointState = {
        formKey: '', workflowKey: '', recordEntity: '',
        schedule: { mode: 'onDemand', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: '' },
      }
      setState(fresh)
      return serializeEntryPoint(fresh)
    }
    let parsed: unknown
    try { parsed = JSON.parse(rawContent) } catch { return null }
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return null
    const record = parsed as Record<string, unknown>
    const loaded: EntryPointState = {
      formKey: typeof record.formKey === 'string' ? record.formKey : '',
      workflowKey: typeof record.workflowKey === 'string' ? record.workflowKey : '',
      recordEntity: typeof record.recordEntity === 'string' ? record.recordEntity : '',
      schedule: cronToSchedule(typeof record.cron === 'string' ? record.cron : undefined),
    }
    setState(loaded)
    return serializeEntryPoint(loaded)
  }, [])

  const serialized = useMemo(() => serializeEntryPoint(state), [state])
  const draft = useDefinitionDraft({
    application, kind: 'EntryPoint', definitionKey, currentSerialized: serialized,
    onApplyContent, onSaved, onDeleted, onDirtyChange,
  })

  useEffect(() => {
    const controller = new AbortController()
    void listAppDefinitions(application, controller.signal)
      .then((items) => { if (!controller.signal.aborted) setDefinitions(items) })
      .catch(() => {})
    return () => controller.abort()
  }, [application])

  const forms = useMemo(() => definitions.filter((i) => i.kind === 'Form').map((i) => i.key).sort(), [definitions])
  const workflows = useMemo(() => definitions.filter((i) => i.kind === 'Workflow').map((i) => i.key).sort(), [definitions])
  const entities = useMemo(() => definitions.filter((i) => i.kind === 'DataModel').map((i) => i.key).sort(), [definitions])

  const readOnly = !draft.canEdit
  const disabled = readOnly || draft.saving
  const formError = findFieldError(draft.validation.fieldErrors, 'formKey')
  const workflowError = findFieldError(draft.validation.fieldErrors, 'workflowKey')
  const entityError = findFieldError(draft.validation.fieldErrors, 'recordEntity')
  const cronError = findFieldError(draft.validation.fieldErrors, 'cron')
  const dayNames = useMemo(() => DAY_KEYS.map((key) => t(key)), [t])

  const scheduleSummary = useMemo(() => {
    const { schedule } = state
    if (schedule.mode === 'onDemand') return t('entryPoint.summaryOnDemand')
    if (schedule.mode === 'daily') return t('entryPoint.summaryDaily').replace('{time}', schedule.time)
    if (schedule.mode === 'weekly') {
      const labels = schedule.days.length > 0
        ? schedule.days.map((d) => dayNames[d]).join(locale === 'ar' ? '، ' : ', ')
        : dayNames[1]
      return t('entryPoint.summaryWeekly').replace('{days}', labels).replace('{time}', schedule.time)
    }
    if (schedule.mode === 'monthly') {
      return t('entryPoint.summaryMonthly').replace('{day}', String(schedule.dayOfMonth)).replace('{time}', schedule.time)
    }
    return t('entryPoint.summaryAdvanced').replace('{cron}', schedule.rawCron.trim() || '—')
  }, [dayNames, locale, state, t])

  const updateSchedule = (patch: Partial<ScheduleState>) => {
    draft.clearFeedback()
    setState((current) => ({ ...current, schedule: { ...current.schedule, ...patch } }))
  }

  function changeMode(nextMode: ScheduleMode) {
    draft.clearFeedback()
    setState((current) => ({
      ...current,
      schedule: nextMode === 'advanced'
        ? { ...current.schedule, mode: 'advanced', rawCron: scheduleToCron(current.schedule) ?? '0 8 * * 1' }
        : { ...current.schedule, mode: nextMode },
    }))
  }

  function toggleDay(day: number) {
    draft.clearFeedback()
    setState((current) => {
      const exists = current.schedule.days.includes(day)
      const days = exists ? current.schedule.days.filter((d) => d !== day) : [...current.schedule.days, day].sort((a, b) => a - b)
      return { ...current, schedule: { ...current.schedule, days } }
    })
  }

  async function handleCopyJson() {
    try {
      await navigator.clipboard?.writeText(serialized)
      setCopied(true)
      window.setTimeout(() => setCopied(false), 1800)
    } catch { setCopied(false) }
  }

  if (draft.loadError) {
    return (
      <Alert variant="destructive">
        <AlertDescription>{t(draft.loadError.key)}{draft.loadError.detail ? ` (${draft.loadError.detail})` : ''}</AlertDescription>
      </Alert>
    )
  }
  if (!draft.loaded) {
    return (
      <div role="status" aria-label={t('common.loading')} className="space-y-4">
        <Skeleton className="h-44 w-full" />
        <Skeleton className="h-28 w-full" />
      </div>
    )
  }

  const showTemplate = !readOnly && draft.isNew && !state.formKey && !state.workflowKey
    && !state.recordEntity && state.schedule.mode === 'onDemand'

  return (
    <div className="space-y-5">
      {draft.validation.messages.length > 0 && (
        <Alert variant="destructive">
          <AlertDescription className="space-y-1">
            {draft.validation.messages.map((message, index) => <p key={index}>{message}</p>)}
          </AlertDescription>
        </Alert>
      )}
      {draft.notice && (
        <Alert variant="success"><AlertDescription role="status" aria-live="polite">{draft.notice}</AlertDescription></Alert>
      )}
      {readOnly && <Alert variant="info"><AlertDescription>{t('studio.readOnly')}</AlertDescription></Alert>}

      {showTemplate && (
        <Card className="border-dashed bg-[var(--primary-soft)]/40">
          <CardContent className="flex flex-wrap items-center justify-between gap-3 py-4">
            <div className="space-y-0.5">
              <p className="flex items-center gap-1.5 text-sm font-semibold text-foreground">
                <SparklesIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('studio.startFromTemplate')}</span>
              </p>
              <p className="text-xs text-muted-foreground">{t('entryPoint.templateBlankHint')}</p>
            </div>
            <Button
              type="button" variant="outline" size="sm"
              onClick={() => {
                draft.clearFeedback()
                setState({
                  formKey: forms[0] ?? '', workflowKey: workflows[0] ?? '', recordEntity: entities[0] ?? '',
                  schedule: { mode: 'onDemand', time: DEFAULT_TIME, days: [1], dayOfMonth: 1, rawCron: '' },
                })
              }}
            >
              {t('entryPoint.templateBlank')}
            </Button>
          </CardContent>
        </Card>
      )}

      <div className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_22rem] lg:items-start">
        <div className="space-y-5">
          <Card>
            <CardHeader className="border-b border-border pb-4">
              <CardTitle className="flex items-center gap-2 text-base font-semibold">
                <CalendarClockIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('entryPoint.title')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="space-y-6 pt-6">
              <div className="rounded-xl border border-border bg-muted/35 p-4 text-sm leading-relaxed text-foreground">
                <div className="space-y-4">
                  <div className="grid items-center gap-x-4 gap-y-2 md:grid-cols-[13rem_auto_auto] md:justify-start">
                    <div className="flex items-center gap-3">
                      <span aria-hidden="true" className="flex size-6 shrink-0 items-center justify-center rounded-full bg-[var(--primary-soft)] text-xs font-semibold text-primary ring-1 ring-[var(--primary-border)]">1</span>
                      <span className="font-medium text-foreground">{t('entryPoint.sentenceWhen')}</span>
                    </div>
                    <div>
                      <label htmlFor="ep-form-key" className="sr-only">{t('entryPoint.formLabel')}</label>
                      <SearchableSelector
                        id="ep-form-key" label={t('entryPoint.formLabel')} value={state.formKey} options={forms}
                        disabled={disabled} error={formError} placeholder={t('studio.selectPlaceholder')}
                        searchPlaceholder={t('studio.searchPlaceholder')} noMatchesLabel={t('studio.noMatches')}
                        missingLabel={(k) => t('studio.missingReference').replace('{key}', k)}
                        onChange={(next) => { draft.clearFeedback(); setState((c) => ({ ...c, formKey: next })) }}
                      />
                    </div>
                    <span aria-hidden="true" />
                  </div>
                  <div className="grid items-center gap-x-4 gap-y-2 md:grid-cols-[13rem_auto_auto] md:justify-start">
                    <div className="flex items-center gap-3">
                      <span aria-hidden="true" className="flex size-6 shrink-0 items-center justify-center rounded-full bg-[var(--primary-soft)] text-xs font-semibold text-primary ring-1 ring-[var(--primary-border)]">2</span>
                      <span className="font-medium text-foreground">{t('entryPoint.sentenceStart')}</span>
                    </div>
                    <div>
                      <label htmlFor="ep-workflow-key" className="sr-only">{t('entryPoint.workflowLabel')}</label>
                      <SearchableSelector
                        id="ep-workflow-key" label={t('entryPoint.workflowLabel')} value={state.workflowKey} options={workflows}
                        disabled={disabled} error={workflowError} placeholder={t('studio.selectPlaceholder')}
                        searchPlaceholder={t('studio.searchPlaceholder')} noMatchesLabel={t('studio.noMatches')}
                        missingLabel={(k) => t('studio.missingReference').replace('{key}', k)}
                        onChange={(next) => { draft.clearFeedback(); setState((c) => ({ ...c, workflowKey: next })) }}
                      />
                    </div>
                    <span aria-hidden="true" />
                  </div>
                  <div className="grid items-center gap-x-4 gap-y-2 md:grid-cols-[13rem_auto_auto] md:justify-start">
                    <div className="flex items-center gap-3">
                      <span aria-hidden="true" className="flex size-6 shrink-0 items-center justify-center rounded-full bg-[var(--primary-soft)] text-xs font-semibold text-primary ring-1 ring-[var(--primary-border)]">3</span>
                      <span className="font-medium text-foreground">{t('entryPoint.sentenceSaveAs')}</span>
                    </div>
                    <div>
                      <label htmlFor="ep-entity-key" className="sr-only">{t('entryPoint.entityLabel')}</label>
                      <SearchableSelector
                        id="ep-entity-key" label={t('entryPoint.entityLabel')} value={state.recordEntity} options={entities}
                        disabled={disabled} error={entityError} placeholder={t('studio.selectPlaceholder')}
                        searchPlaceholder={t('studio.searchPlaceholder')} noMatchesLabel={t('studio.noMatches')}
                        missingLabel={(k) => t('studio.missingReference').replace('{key}', k)}
                        onChange={(next) => { draft.clearFeedback(); setState((c) => ({ ...c, recordEntity: next })) }}
                      />
                    </div>
                    <span className="text-muted-foreground">{t('entryPoint.sentenceRecord')}</span>
                  </div>
                </div>
              </div>

              <div className="space-y-4">
                <div className="flex flex-wrap items-end gap-4">
                  <div className="space-y-1.5">
                    <label htmlFor="ep-schedule-mode" className="text-sm font-medium text-foreground">{t('entryPoint.scheduleMode')}</label>
                    <div className="flex flex-wrap items-center gap-2">
                      <span className="text-sm text-muted-foreground">{t('entryPoint.sentenceRunIt')}</span>
                      <ChoiceSelect
                        id="ep-schedule-mode" label={t('entryPoint.scheduleMode')} disabled={disabled} value={state.schedule.mode}
                        onChange={(next) => changeMode(next as ScheduleMode)}
                        options={(['onDemand', 'daily', 'weekly', 'monthly', 'advanced'] as const).map((mode) => ({ value: mode, label: t(`entryPoint.mode.${mode}` as const) }))}
                      />
                    </div>
                  </div>

                  {state.schedule.mode === 'monthly' && (
                    <div className="space-y-1.5">
                      <label htmlFor="ep-schedule-dom" className="text-sm font-medium text-foreground">{t('entryPoint.dayOfMonthLabel')}</label>
                      <ChoiceSelect
                        id="ep-schedule-dom" label={t('entryPoint.dayOfMonthLabel')} disabled={disabled} value={String(state.schedule.dayOfMonth)}
                        onChange={(next) => updateSchedule({ dayOfMonth: Number(next) })} className="min-w-32"
                        options={Array.from({ length: 31 }, (_, i) => i + 1).map((day) => ({ value: String(day), label: t('entryPoint.dayOfMonthOption').replace('{day}', String(day)) }))}
                      />
                    </div>
                  )}

                  {(state.schedule.mode === 'daily' || state.schedule.mode === 'weekly' || state.schedule.mode === 'monthly') && (
                    <div className="space-y-1.5">
                      <label htmlFor="ep-schedule-time" className="text-sm font-medium text-foreground">{t('entryPoint.timeLabel')}</label>
                      <div className="flex items-center gap-2">
                        <input
                          id="ep-schedule-time" type="time" disabled={disabled} value={state.schedule.time}
                          onChange={(e) => updateSchedule({ time: e.target.value })} className={controlClass}
                        />
                        <span className="text-xs font-medium text-muted-foreground">{t('entryPoint.utc')}</span>
                      </div>
                    </div>
                  )}
                </div>

                {state.schedule.mode === 'weekly' && (
                  <fieldset className="space-y-2">
                    <legend className="text-sm font-medium text-foreground">{t('entryPoint.daysLabel')}</legend>
                    <div className="flex flex-wrap gap-2">
                      {[0, 1, 2, 3, 4, 5, 6].map((day) => {
                        const selected = state.schedule.days.includes(day)
                        return (
                          <button
                            key={day} type="button" disabled={disabled} aria-pressed={selected} onClick={() => toggleDay(day)}
                            className={cn(
                              'inline-flex min-h-9 max-md:min-h-11 items-center rounded-lg border px-3 py-1.5 text-xs font-medium transition-colors',
                              'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:opacity-50',
                              selected ? 'border-primary bg-[var(--primary-soft)] text-primary' : 'border-border bg-background text-muted-foreground hover:text-foreground',
                            )}
                          >
                            {dayNames[day]}
                          </button>
                        )
                      })}
                    </div>
                    {state.schedule.days.length === 0 && (
                      <p className="text-xs font-medium text-[var(--warning-fg)]">{t('entryPoint.selectDayHint')}</p>
                    )}
                  </fieldset>
                )}

                {state.schedule.mode === 'advanced' && (
                  <div className="space-y-1.5">
                    <label htmlFor="ep-schedule-cron" className="text-sm font-medium text-foreground">{t('entryPoint.cronLabel')}</label>
                    <Input
                      id="ep-schedule-cron" disabled={disabled} value={state.schedule.rawCron}
                      onChange={(e) => updateSchedule({ rawCron: e.target.value })}
                      aria-invalid={Boolean(cronError)} className="font-mono [direction:ltr] text-start"
                    />
                    <p className="text-xs text-muted-foreground">{t('entryPoint.cronHint')}</p>
                    {cronError && <p className="text-xs font-medium text-destructive">{cronError}</p>}
                  </div>
                )}

                <div role="status" aria-live="polite" className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border bg-card px-4 py-3 text-sm">
                  <span className="font-medium text-muted-foreground">{t('entryPoint.summaryLabel')}</span>
                  <span className="font-semibold text-foreground">{scheduleSummary}</span>
                </div>
              </div>
            </CardContent>
          </Card>

          <details className="rounded-xl border border-border bg-card">
            <summary className="flex cursor-pointer items-center gap-2 px-4 py-3 text-sm font-medium text-muted-foreground hover:text-foreground">
              <CodeIcon className="size-4" aria-hidden="true" />
              <span>{t('studio.viewAsJson')}</span>
            </summary>
            <div className="space-y-2 border-t border-border px-4 py-3">
              <div className="flex justify-end">
                <Button type="button" variant="outline" size="sm" onClick={() => void handleCopyJson()}>
                  {copied ? <CheckIcon aria-hidden="true" /> : <CopyIcon aria-hidden="true" />}
                  <span>{copied ? t('studio.copied') : t('studio.copy')}</span>
                </Button>
              </div>
              <pre className="overflow-x-auto rounded-lg border border-border bg-muted/50 p-3 font-mono text-xs text-foreground [direction:ltr] text-start">
                {serialized}
              </pre>
            </div>
          </details>
        </div>

        <Card className="lg:sticky lg:top-6">
          <CardHeader className="border-b border-border pb-4">
            <CardTitle className="text-sm font-semibold">{t('entryPoint.previewTitle')}</CardTitle>
          </CardHeader>
          <CardContent className="space-y-4 pt-5">
            <div className="flex flex-col justify-between gap-4 rounded-xl border border-border bg-card p-5 shadow-[var(--shadow-xs)]">
              <div className="flex items-start justify-between gap-3">
                <div className="flex size-10 shrink-0 items-center justify-center rounded-xl bg-[var(--primary-soft)] text-primary">
                  <PlayCircleIcon className="size-5" aria-hidden="true" />
                </div>
                <ArrowRightIcon className="size-4 shrink-0 text-muted-foreground rtl:rotate-180" aria-hidden="true" />
              </div>
              <div className="space-y-1">
                <div className="text-base font-semibold tracking-tight text-foreground">{definitionKey}</div>
                <div className="text-xs text-muted-foreground">{state.recordEntity || t('studio.selectPlaceholder')}</div>
              </div>
            </div>

            <dl className="space-y-2 rounded-lg border border-border bg-muted/30 p-3 text-xs">
              <div className="flex items-center justify-between gap-2">
                <dt className="text-muted-foreground">{t('entryPoint.formLabel')}</dt>
                <dd className="font-medium text-foreground">{state.formKey || '—'}</dd>
              </div>
              <div className="flex items-center justify-between gap-2">
                <dt className="text-muted-foreground">{t('entryPoint.workflowLabel')}</dt>
                <dd className="font-medium text-foreground">{state.workflowKey || '—'}</dd>
              </div>
              <div className="flex items-center justify-between gap-2">
                <dt className="text-muted-foreground">{t('entryPoint.scheduleMode')}</dt>
                <dd className="text-end font-medium text-foreground">{scheduleSummary}</dd>
              </div>
            </dl>
          </CardContent>
        </Card>
      </div>

      {!readOnly && (
        <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-sm">
          <div className="flex items-center gap-2">
            {(draft.isNew || draft.isDirty) && (
              <Badge variant={draft.isDirty ? 'gold' : 'secondary'}>
                {t(draft.isNew ? 'studio.notPublished' : 'studio.differsFromActive')}
              </Badge>
            )}
            <span className="text-xs text-muted-foreground egx-tabular">
              {t('studio.draftRevision').replace('{revision}', String(draft.revision))}
            </span>
          </div>
          <div className="flex flex-wrap items-center gap-2.5">
            {draft.hasActive && (
              <Button type="button" variant="outline" disabled={draft.saving} onClick={() => void draft.discard()}>
                <Undo2Icon aria-hidden="true" /><span>{t('studio.discard')}</span>
              </Button>
            )}
            {!draft.isNew && !draft.hasActive && (
              <Button type="button" variant="destructive" disabled={draft.saving} ref={deleteTriggerRef} onClick={() => setDeleteOpen(true)}>
                <Trash2Icon aria-hidden="true" /><span>{t('studio.deleteDraft')}</span>
              </Button>
            )}
            <Button type="button" loading={draft.saving} disabled={draft.saving} onClick={() => void draft.save(serialized)}>
              <SaveIcon aria-hidden="true" /><span>{t('studio.saveDraft')}</span>
            </Button>
          </div>
        </div>
      )}

      <DeleteDraftDialog
        open={deleteOpen} mode="delete" definitionLabel={`EntryPoint · ${definitionKey}`} busy={draft.saving}
        triggerRef={deleteTriggerRef} onOpenChange={setDeleteOpen}
        onConfirm={() => { setDeleteOpen(false); void draft.remove() }}
      />
    </div>
  )
}
