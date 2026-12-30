import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  ArrowDownIcon, ArrowUpIcon, CheckIcon, ChevronDownIcon, CodeIcon, CopyIcon, GripVerticalIcon,
  LayoutTemplateIcon, MenuIcon, PlayCircleIcon, PlusIcon, SaveIcon, SparklesIcon, StarIcon, Trash2Icon, Undo2Icon, XIcon,
} from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { languageInfo } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { EmptyState } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import { cn } from '../ui/lib/utils'
import { DeleteDraftDialog } from './DeleteDraftDialog'
import { readPageTitle } from './pageAdapter'
import { fetchDefinitionJson, findFieldError, listAppDefinitions, useDefinitionDraft } from './definitionDraft'

export interface MenuEditorProps {
  application: string
  definitionKey: string
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

type MenuItemKind = 'Page' | 'EntryPoint'

interface MenuItemDocument {
  key: string
  label: { ar: string; en: string }
  kind: MenuItemKind
  target: string
  order: number
}

interface MenuItemRow {
  uid: string
  keyTouched: boolean
  item: MenuItemDocument
}

interface MenuState {
  items: MenuItemRow[]
  defaultLandingPage?: string
}

const KEY_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/

const selectorButtonClass = cn(
  'h-10 max-md:min-h-11 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground',
  'shadow-[var(--shadow-xs)] transition-[border-color,box-shadow] duration-150 outline-none',
  'focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:cursor-not-allowed disabled:opacity-50',
)

const landingPathFor = (kind: MenuItemKind, target: string) =>
  kind === 'EntryPoint' ? `/runtime/entry-points/${encodeURIComponent(target)}` : `/runtime/pages/${encodeURIComponent(target)}`

function serializeMenu(state: MenuState): string {
  const items: MenuItemDocument[] = state.items.map((row, index) => ({
    key: row.item.key,
    label: { ar: row.item.label.ar, en: row.item.label.en },
    kind: row.item.kind,
    target: row.item.target,
    order: index + 1,
  }))
  const doc: { items: MenuItemDocument[]; defaultLandingPage?: string } = { items }
  if (state.defaultLandingPage && state.defaultLandingPage.trim() !== '') doc.defaultLandingPage = state.defaultLandingPage
  return JSON.stringify(doc, null, 2)
}

function findItemError(fieldErrors: Record<string, string>, index: number, field: string): string | undefined {
  const pattern = new RegExp(`^\\$?\\.?items\\[${index}\\]\\.${field}$`, 'i')
  for (const [key, value] of Object.entries(fieldErrors)) {
    if (pattern.test(key)) return value
  }
  return undefined
}

interface TargetComboboxProps {
  id: string; label: string; value: string; options: readonly string[]; disabled: boolean
  error?: string; placeholder: string; searchPlaceholder: string; noMatchesLabel: string
  missingLabel: (key: string) => string; onChange: (next: string) => void
}

function TargetCombobox({
  id, label, value, options, disabled, error, placeholder, searchPlaceholder, noMatchesLabel, missingLabel, onChange,
}: TargetComboboxProps) {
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
    <div ref={containerRef} className="relative space-y-1">
      <div className="flex flex-wrap items-center gap-2">
        <button
          id={id} type="button" role="combobox" disabled={disabled} aria-expanded={open}
          aria-controls={listboxId} aria-invalid={Boolean(error)} aria-label={label}
          onClick={() => { setQuery(''); setOpen((c) => !c) }}
          className={cn(
            selectorButtonClass, 'flex items-center justify-between gap-2 text-start font-medium',
            value === '' && 'font-normal text-muted-foreground', error && 'border-destructive',
          )}
        >
          <span className="truncate">{value || placeholder}</span>
          <ChevronDownIcon className="size-4 shrink-0 opacity-65" aria-hidden="true" />
        </button>
        {isMissing && <StatusBadge tone="warning">{missingLabel(value)}</StatusBadge>}
      </div>

      {open && (
        <div className="absolute top-full start-0 z-30 mt-1.5 w-72 max-w-full rounded-xl border border-border bg-popover p-2 text-popover-foreground shadow-[var(--shadow-elevated)]">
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
                  {!options.includes(option) && <Badge variant="outline" className="text-[0.6875rem]">!</Badge>}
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

export function MenuEditor({
  application, definitionKey, onSaved, onDeleted, onDirtyChange,
}: MenuEditorProps) {
  const { t, locale } = useLocale()
  const uidCounterRef = useRef(0)
  const nextUid = useCallback(() => `menu-row-${(uidCounterRef.current += 1)}`, [])

  const [state, setState] = useState<MenuState>({ items: [] })
  const [pages, setPages] = useState<string[]>([])
  const [entryPoints, setEntryPoints] = useState<string[]>([])
  const [dragIndex, setDragIndex] = useState<number | null>(null)
  const [noPagesNotice, setNoPagesNotice] = useState(false)
  const [deleteOpen, setDeleteOpen] = useState(false)
  const [copied, setCopied] = useState(false)
  const deleteTriggerRef = useRef<HTMLButtonElement | null>(null)

  const onApplyContent = useCallback((rawContent: string | null): string | null => {
    if (rawContent === null) { const fresh: MenuState = { items: [] }; setState(fresh); return serializeMenu(fresh) }
    let parsed: unknown
    try { parsed = JSON.parse(rawContent) } catch { return null }
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return null
    const record = parsed as Record<string, unknown>
    if (!Array.isArray(record.items)) return null

    const parsedRows: MenuItemRow[] = []
    for (let index = 0; index < record.items.length; index += 1) {
      const entry = record.items[index]
      if (typeof entry !== 'object' || entry === null) return null
      const item = entry as Record<string, unknown>
      const rawLabel = typeof item.label === 'object' && item.label !== null ? (item.label as Record<string, unknown>) : {}
      const key = typeof item.key === 'string' ? item.key : ''
      parsedRows.push({
        uid: nextUid(),
        keyTouched: key !== '',
        item: {
          key,
          label: {
            ar: typeof rawLabel.ar === 'string' ? rawLabel.ar : '',
            en: typeof rawLabel.en === 'string' ? rawLabel.en : '',
          },
          kind: item.kind === 'EntryPoint' ? 'EntryPoint' : 'Page',
          target: typeof item.target === 'string' ? item.target : '',
          order: typeof item.order === 'number' && Number.isFinite(item.order) ? item.order : index + 1,
        },
      })
    }

    parsedRows.sort((a, b) => a.item.order - b.item.order)
    const loaded: MenuState = {
      items: parsedRows.map((row, idx) => ({ ...row, item: { ...row.item, order: idx + 1 } })),
      defaultLandingPage: typeof record.defaultLandingPage === 'string' && record.defaultLandingPage.trim() !== ''
        ? record.defaultLandingPage : undefined,
    }
    setState(loaded)
    return serializeMenu(loaded)
  }, [nextUid])

  const serialized = useMemo(() => serializeMenu(state), [state])
  const draft = useDefinitionDraft({
    application, kind: 'Menu', definitionKey, currentSerialized: serialized,
    onApplyContent, onSaved, onDeleted, onDirtyChange,
  })

  useEffect(() => {
    const controller = new AbortController()
    void listAppDefinitions(application, controller.signal).then((defs) => {
      if (controller.signal.aborted) return
      setPages(defs.filter((i) => i.kind === 'Page').map((i) => i.key).sort())
      setEntryPoints(defs.filter((i) => i.kind === 'EntryPoint').map((i) => i.key).sort())
    }).catch(() => {})
    return () => controller.abort()
  }, [application])

  const readOnly = !draft.canEdit
  const disabled = readOnly || draft.saving
  const landingError = findFieldError(draft.validation.fieldErrors, 'defaultLandingPage')
  const matchingLandingUid = useMemo(() => {
    if (!state.defaultLandingPage) return null
    return state.items.find((r) => r.item.target !== '' && landingPathFor(r.item.kind, r.item.target) === state.defaultLandingPage)?.uid ?? null
  }, [state.defaultLandingPage, state.items])
  const hasCustomLanding = Boolean(state.defaultLandingPage && !matchingLandingUid)

  function addItem() {
    draft.clearFeedback(); setNoPagesNotice(false)
    setState((current) => ({
      ...current,
      items: [...current.items, {
        uid: nextUid(), keyTouched: false,
        item: { key: '', label: { ar: '', en: '' }, kind: 'Page', target: '', order: current.items.length + 1 },
      }],
    }))
  }

  async function populateFromAppPages() {
    draft.clearFeedback()
    if (pages.length === 0) { setNoPagesNotice(true); return }
    setNoPagesNotice(false)
    const rows = await Promise.all(pages.map(async (pageKey, index): Promise<MenuItemRow> => {
      const json = await fetchDefinitionJson(application, 'Page', pageKey).catch(() => null)
      let title = readPageTitle(undefined)
      if (typeof json === 'object' && json !== null && 'root' in json && typeof json.root === 'object' && json.root !== null) {
        const root = json.root as Record<string, unknown>
        if ('props' in root && typeof root.props === 'object' && root.props !== null) {
          title = readPageTitle((root.props as Record<string, unknown>).title)
        }
      }
      const ar = title.ar.trim()
      const en = title.en.trim()
      return {
        uid: nextUid(), keyTouched: false,
        item: { key: pageKey, label: { ar: ar || en || pageKey, en: en || ar || pageKey }, kind: 'Page', target: pageKey, order: index + 1 },
      }
    }))
    setState((current) => ({ ...current, items: rows }))
  }

  function removeItem(index: number) {
    draft.clearFeedback()
    setState((current) => {
      const targetRow = current.items[index]
      const removedLanding = targetRow && targetRow.item.target !== ''
        && landingPathFor(targetRow.item.kind, targetRow.item.target) === current.defaultLandingPage
      return {
        items: current.items.filter((_, idx) => idx !== index).map((row, idx) => ({ ...row, item: { ...row.item, order: idx + 1 } })),
        defaultLandingPage: removedLanding ? undefined : current.defaultLandingPage,
      }
    })
  }

  function moveItem(from: number, to: number) {
    if (to < 0 || to >= state.items.length || from === to) return
    draft.clearFeedback()
    setState((current) => {
      const next = [...current.items]
      const [moved] = next.splice(from, 1)
      if (!moved) return current
      next.splice(to, 0, moved)
      return { ...current, items: next.map((row, idx) => ({ ...row, item: { ...row.item, order: idx + 1 } })) }
    })
  }

  function updateItem(index: number, updater: (row: MenuItemRow) => MenuItemRow) {
    draft.clearFeedback()
    setState((current) => ({ ...current, items: current.items.map((row, idx) => (idx === index ? updater(row) : row)) }))
  }

  function toggleLandingForRow(row: MenuItemRow) {
    if (!row.item.target) return
    draft.clearFeedback()
    const path = landingPathFor(row.item.kind, row.item.target)
    setState((c) => ({ ...c, defaultLandingPage: c.defaultLandingPage === path ? undefined : path }))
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
        <Skeleton className="h-36 w-full" /><Skeleton className="h-36 w-full" />
      </div>
    )
  }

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

      <div className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_22rem] lg:items-start">
        <div className="space-y-5">
          <Card>
            <CardHeader className="border-b border-border pb-4">
              <div className="flex flex-wrap items-center justify-between gap-3">
                <CardTitle className="flex items-center gap-2 text-base font-semibold">
                  <MenuIcon className="size-4 text-primary" aria-hidden="true" />
                  <span>{t('menu.title')}</span>
                </CardTitle>
                {!readOnly && (
                  <Button type="button" size="sm" disabled={disabled} onClick={addItem}>
                    <PlusIcon aria-hidden="true" /><span>{t('menu.addItem')}</span>
                  </Button>
                )}
              </div>
            </CardHeader>
            <CardContent className="flex flex-wrap items-center justify-between gap-3 py-4">
              <div className="flex flex-wrap items-center gap-2 text-sm">
                <span className="font-medium text-muted-foreground">{t('menu.defaultLanding')}:</span>
                {hasCustomLanding && state.defaultLandingPage ? (
                  <Badge variant="gold">{t('menu.customLanding').replace('{path}', state.defaultLandingPage)}</Badge>
                ) : state.defaultLandingPage ? (
                  <Badge variant="gold" className="font-mono text-xs [direction:ltr]">{state.defaultLandingPage}</Badge>
                ) : (
                  <Badge variant="secondary">{t('menu.landingNone')}</Badge>
                )}
              </div>
              {!readOnly && (
                <Button
                  type="button" variant="outline" size="sm" aria-pressed={!state.defaultLandingPage}
                  disabled={disabled || !state.defaultLandingPage}
                  onClick={() => { draft.clearFeedback(); setState((c) => ({ ...c, defaultLandingPage: undefined })) }}
                >
                  {t('menu.landingNone')}
                </Button>
              )}
              {landingError && <p className="w-full text-xs font-medium text-destructive">{landingError}</p>}
            </CardContent>
          </Card>

          {state.items.length === 0 ? (
            <Card>
              <CardContent className="py-8">
                <EmptyState
                  icon={<SparklesIcon className="size-6" aria-hidden="true" />}
                  title={t('menu.emptyTitle')} description={t('menu.emptyDescription')}
                  action={!readOnly ? (
                    <div className="flex flex-wrap items-center justify-center gap-2.5">
                      <Button type="button" variant="outline" size="sm" disabled={disabled} onClick={() => void populateFromAppPages()}>
                        <LayoutTemplateIcon aria-hidden="true" /><span>{t('menu.templateFromPages')}</span>
                      </Button>
                      <Button type="button" size="sm" disabled={disabled} onClick={addItem}>
                        <PlusIcon aria-hidden="true" /><span>{t('menu.addItem')}</span>
                      </Button>
                    </div>
                  ) : undefined}
                />
                {noPagesNotice && <p className="mt-3 text-center text-xs text-muted-foreground">{t('menu.noPagesFound')}</p>}
              </CardContent>
            </Card>
          ) : (
            <div className="space-y-4">
              {state.items.map((row, index) => {
                const { item } = row
                const targets = item.kind === 'EntryPoint' ? entryPoints : pages
                const isLanding = item.target !== '' && landingPathFor(item.kind, item.target) === state.defaultLandingPage
                const keyInvalid = item.key !== '' && !KEY_PATTERN.test(item.key)
                const keyError = findItemError(draft.validation.fieldErrors, index, 'key')
                const targetError = findItemError(draft.validation.fieldErrors, index, 'target')
                const arError = findItemError(draft.validation.fieldErrors, index, 'label\\.ar')
                const enError = findItemError(draft.validation.fieldErrors, index, 'label\\.en')

                return (
                  <Card
                    key={row.uid} draggable={!disabled}
                    onDragStart={() => setDragIndex(index)} onDragOver={(e) => e.preventDefault()}
                    onDrop={() => { if (dragIndex !== null) moveItem(dragIndex, index); setDragIndex(null) }}
                    onDragEnd={() => setDragIndex(null)}
                    className={cn(dragIndex === index && 'border-primary ring-2 ring-[var(--ring-soft)]')}
                  >
                    <CardContent className="space-y-4 pt-5">
                      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border pb-3">
                        <div className="flex items-center gap-2">
                          <span title={t('menu.dragHandle')} aria-hidden="true"
                            className="inline-flex size-8 cursor-grab items-center justify-center rounded-md text-muted-foreground hover:bg-muted">
                            <GripVerticalIcon className="size-4" />
                          </span>
                          <Badge variant="secondary" className="egx-tabular">#{item.order}</Badge>
                          <Button
                            type="button" variant={isLanding ? 'secondary' : 'outline'} size="sm"
                            aria-pressed={isLanding} disabled={disabled || item.target === ''}
                            onClick={() => toggleLandingForRow(row)}
                            className={cn(isLanding && 'border-[var(--gold)] bg-[var(--gold)]/15 text-[var(--gold-fg)]')}
                          >
                            <StarIcon className={cn('size-3.5', isLanding && 'fill-current')} aria-hidden="true" />
                            <span>{t('menu.setDefaultLanding')}</span>
                          </Button>
                        </div>

                        {!readOnly && (
                          <div className="flex items-center gap-1.5">
                            <Button type="button" variant="outline" size="sm" disabled={disabled || index === 0}
                              aria-label={`${t('menu.moveUp')} #${item.order}`} onClick={() => moveItem(index, index - 1)}>
                              <ArrowUpIcon className="size-4" aria-hidden="true" />
                              <span className="sr-only sm:not-sr-only">{t('menu.moveUp')}</span>
                            </Button>
                            <Button type="button" variant="outline" size="sm" disabled={disabled || index === state.items.length - 1}
                              aria-label={`${t('menu.moveDown')} #${item.order}`} onClick={() => moveItem(index, index + 1)}>
                              <ArrowDownIcon className="size-4" aria-hidden="true" />
                              <span className="sr-only sm:not-sr-only">{t('menu.moveDown')}</span>
                            </Button>
                            <Button type="button" variant="ghost" size="sm" disabled={disabled}
                              aria-label={`${t('menu.removeItem')} #${item.order}`} onClick={() => removeItem(index)}
                              className="text-destructive hover:bg-[var(--destructive-soft)] hover:text-destructive">
                              <XIcon className="size-4" aria-hidden="true" />
                              <span className="sr-only sm:not-sr-only">{t('menu.removeItem')}</span>
                            </Button>
                          </div>
                        )}
                      </div>

                      <div className="grid gap-4 sm:grid-cols-2">
                        <div className="space-y-1.5">
                          <label htmlFor={`menu-label-ar-${row.uid}`} className="text-sm font-medium">{t('menu.labelAr')}</label>
                          <Input
                            id={`menu-label-ar-${row.uid}`} dir={languageInfo.ar.direction} lang={languageInfo.ar.tag}
                            disabled={disabled} value={item.label.ar} aria-invalid={Boolean(arError)}
                            onChange={(e) => updateItem(index, (c) => ({ ...c, item: { ...c.item, label: { ...c.item.label, ar: e.target.value } } }))}
                          />
                          {arError && <p className="text-xs font-medium text-destructive">{arError}</p>}
                        </div>
                        <div className="space-y-1.5">
                          <label htmlFor={`menu-label-en-${row.uid}`} className="text-sm font-medium">{t('menu.labelEn')}</label>
                          <Input
                            id={`menu-label-en-${row.uid}`} dir={languageInfo.en.direction} lang={languageInfo.en.tag}
                            disabled={disabled} value={item.label.en} aria-invalid={Boolean(enError)}
                            onChange={(e) => updateItem(index, (c) => ({ ...c, item: { ...c.item, label: { ...c.item.label, en: e.target.value } } }))}
                          />
                          {enError && <p className="text-xs font-medium text-destructive">{enError}</p>}
                        </div>
                      </div>

                      <div className="grid gap-4 sm:grid-cols-3">
                        <fieldset className="space-y-1.5">
                          <legend className="text-sm font-medium">{t('menu.kind')}</legend>
                          <div className="flex h-10 max-md:min-h-11 items-center gap-3 rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3">
                            {(['Page', 'EntryPoint'] as const).map((optionKind) => (
                              <label key={optionKind} className="inline-flex cursor-pointer items-center gap-1.5 text-sm">
                                <input
                                  type="radio" name={`menu-kind-${row.uid}`} disabled={disabled} checked={item.kind === optionKind}
                                  onChange={() => {
                                    draft.clearFeedback()
                                    setState((current) => {
                                      const rowAt = current.items[index]
                                      if (!rowAt) return current
                                      const wasLanding = rowAt.item.target !== ''
                                        && landingPathFor(rowAt.item.kind, rowAt.item.target) === current.defaultLandingPage
                                      return {
                                        items: current.items.map((e, i) => (i === index ? { ...e, item: { ...e.item, kind: optionKind } } : e)),
                                        defaultLandingPage: wasLanding ? landingPathFor(optionKind, rowAt.item.target) : current.defaultLandingPage,
                                      }
                                    })
                                  }}
                                />
                                <span>{t(`menu.kind.${optionKind}` as const)}</span>
                              </label>
                            ))}
                          </div>
                        </fieldset>

                        <div className="space-y-1.5">
                          <label htmlFor={`menu-target-${row.uid}`} className="text-sm font-medium">{t('menu.target')}</label>
                          <TargetCombobox
                            id={`menu-target-${row.uid}`} label={t('menu.target')} value={item.target} options={targets}
                            disabled={disabled} error={targetError} placeholder={t('studio.selectPlaceholder')}
                            searchPlaceholder={t('studio.searchPlaceholder')} noMatchesLabel={t('studio.noMatches')}
                            missingLabel={(k) => t('studio.missingReference').replace('{key}', k)}
                            onChange={(nextTarget) => {
                              draft.clearFeedback()
                              setState((current) => {
                                const rowAt = current.items[index]
                                if (!rowAt) return current
                                const wasLanding = rowAt.item.target !== ''
                                  && landingPathFor(rowAt.item.kind, rowAt.item.target) === current.defaultLandingPage
                                return {
                                  items: current.items.map((e, i) => (i === index ? {
                                    ...e,
                                    item: {
                                      ...e.item, target: nextTarget,
                                      key: !e.keyTouched || e.item.key === '' ? nextTarget : e.item.key,
                                    },
                                  } : e)),
                                  defaultLandingPage: wasLanding
                                    ? (nextTarget ? landingPathFor(rowAt.item.kind, nextTarget) : undefined)
                                    : current.defaultLandingPage,
                                }
                              })
                            }}
                          />
                        </div>

                        <div className="space-y-1.5">
                          <label htmlFor={`menu-key-${row.uid}`} className="text-sm font-medium">{t('menu.key')}</label>
                          <Input
                            id={`menu-key-${row.uid}`} disabled={disabled} value={item.key}
                            aria-invalid={Boolean(keyError || keyInvalid)} className="font-mono [direction:ltr] text-start"
                            onChange={(e) => updateItem(index, (c) => ({ ...c, keyTouched: true, item: { ...c.item, key: e.target.value } }))}
                          />
                          {(keyError || keyInvalid) && (
                            <p className="text-xs font-medium text-destructive">{keyError ?? '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$'}</p>
                          )}
                        </div>
                      </div>
                    </CardContent>
                  </Card>
                )
              })}
            </div>
          )}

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
            <CardTitle className="text-sm font-semibold">{t('menu.previewTitle')}</CardTitle>
          </CardHeader>
          <CardContent className="pt-4">
            {state.items.length === 0 ? (
              <p className="text-sm text-muted-foreground">{t('menu.previewEmpty')}</p>
            ) : (
              <nav aria-label={t('menu.previewTitle')} className="space-y-1 rounded-xl border border-border bg-sidebar p-2">
                {state.items.map((row) => {
                  const display = locale === 'ar'
                    ? row.item.label.ar || row.item.label.en || row.item.key || '—'
                    : row.item.label.en || row.item.label.ar || row.item.key || '—'
                  const isLanding = row.item.target !== '' && landingPathFor(row.item.kind, row.item.target) === state.defaultLandingPage
                  return (
                    <div
                      key={row.uid}
                      className={cn(
                        'relative flex items-center justify-between gap-2 rounded-lg px-3 py-2 text-sm',
                        isLanding ? 'bg-[var(--primary-soft)] font-semibold text-primary' : 'text-sidebar-foreground',
                      )}
                    >
                      {isLanding && <span aria-hidden="true" className="absolute inset-y-1.5 start-0 w-[3px] rounded-e-full bg-primary" />}
                      <span className="flex min-w-0 items-center gap-2">
                        {row.item.kind === 'EntryPoint'
                          ? <PlayCircleIcon className="size-4 shrink-0" aria-hidden="true" />
                          : <LayoutTemplateIcon className="size-4 shrink-0" aria-hidden="true" />}
                        <span className="truncate">{display}</span>
                      </span>
                      {isLanding && <StarIcon className="size-3.5 shrink-0 fill-current text-[var(--gold)]" aria-hidden="true" />}
                    </div>
                  )
                })}
              </nav>
            )}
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
        open={deleteOpen} mode="delete" definitionLabel={`Menu · ${definitionKey}`} busy={draft.saving}
        triggerRef={deleteTriggerRef} onOpenChange={setDeleteOpen}
        onConfirm={() => { setDeleteOpen(false); void draft.remove() }}
      />
    </div>
  )
}
