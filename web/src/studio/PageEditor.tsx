import '@puckeditor/core/no-external.css'
import { ActionBar, createUsePuck, Drawer, Puck, type Config, type Data, type Fields } from '@puckeditor/core'
import { createElement, useCallback, useEffect, useId, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import {
  ArrowDownIcon,
  ArrowUpIcon,
  BarChart3Icon,
  FileSpreadsheetIcon,
  FileTextIcon,
  GaugeIcon,
  GripVerticalIcon,
  InboxIcon,
  LayersIcon,
  LayoutGridIcon,
  MonitorIcon,
  MousePointerClickIcon,
  RotateCcwIcon,
  SaveIcon,
  SlidersHorizontalIcon,
  SmartphoneIcon,
  Table2Icon,
  TabletIcon,
  Trash2Icon,
  TypeIcon,
  type LucideIcon,
} from 'lucide-react'
import { csrfToken } from '../csrf'
import { defaultTheme, themeVariables, type ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as direction, languageInfo } from '../i18n/strings'
import type { StringKey } from '../i18n/strings'
import {
  builtInComponents,
  isPageDefinition,
  isRecord,
  readerText,
  readLocalisedText,
  type ComponentDefinition,
  type LocalisedText,
  type PageDefinition,
} from '../runtime/pageSchema'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Checkbox } from '../ui/components/checkbox'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { Textarea } from '../ui/components/textarea'
import { cn } from '../ui/lib/utils'
import { listAppDefinitions, useUnsavedWarning } from './definitionDraft'
import { DeleteDraftDialog, type DraftActionMode } from './DeleteDraftDialog'
import { defaultPropsFor, forbiddenProps, fromPuck, toPuck } from './pageAdapter'
import { checkPage } from './pageA11y'
import './pageEditor.css'

const selectControlClass = cn(
  'h-10 max-md:min-h-11 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground',
  'shadow-[var(--shadow-xs)] transition-[border-color,box-shadow,background-color] duration-150 ease-out outline-none',
  'hover:border-[var(--input-hover)] focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:cursor-not-allowed disabled:opacity-50',
)

const sectionHeadingClass = 'text-[0.6875rem] font-semibold uppercase tracking-wider text-muted-foreground'

const usePagePuck = createUsePuck()

const componentIcons: Record<string, LucideIcon> = {
  text: TypeIcon,
  action: MousePointerClickIcon,
  grid: Table2Icon,
  form: FileTextIcon,
  kpi: GaugeIcon,
  chart: BarChart3Icon,
  taskInbox: InboxIcon,
  reportViewer: FileSpreadsheetIcon,
}

function componentIcon(component: string): LucideIcon {
  return componentIcons[component] ?? LayoutGridIcon
}

const breakpoints = [
  { key: 'desktop', testId: 'preview-desktop', width: 1200, labelKey: 'page.desktop', Icon: MonitorIcon },
  { key: 'tablet', testId: 'preview-tablet', width: 768, labelKey: 'page.tablet', Icon: TabletIcon },
  { key: 'mobile', testId: 'preview-mobile', width: 375, labelKey: 'page.mobile', Icon: SmartphoneIcon },
] as const

const propLabelKeys: Record<string, StringKey> = {
  text: 'page.prop.text',
  headingLevel: 'page.prop.headingLevel',
  url: 'page.prop.url',
  label: 'page.prop.label',
  entity: 'page.prop.entity',
  columns: 'page.prop.columns',
  sort: 'page.prop.sort',
  filters: 'page.prop.filters',
  form: 'page.prop.form',
  aggregate: 'page.prop.aggregate',
  valueField: 'page.prop.valueField',
  groupBy: 'page.prop.groupBy',
  chartType: 'page.prop.chartType',
  report: 'page.prop.report',
}

const emptyPage: PageDefinition = { root: { component: 'page', props: {} }, components: {}, roles: [] }

/** The Application's role keys, or why they are not known yet. */
type AppRoles = string[] | 'loading' | 'failed'

export interface PageEditorProps {
  page: PageDefinition
  revision: number
  components: ComponentDefinition[]
  theme: ThemeTokens
  hasActive?: boolean
  definitionLabel?: string
  appRoles?: AppRoles
  onSave: (page: PageDefinition, expectedRevision: number) =>
    Promise<{ revision: number } | { conflict: number }>
  onDiscard: () => void | Promise<void>
  onDelete?: () => Promise<string | null>
  onDirtyChange?: (dirty: boolean) => void
}

function toPuckFields(definition: ComponentDefinition): Fields {
  const fields: Fields = {}
  for (const [name, schema] of Object.entries(definition.props.properties)) {
    if (forbiddenProps.has(name)) continue
    if (schema.enum) fields[name] = { type: 'select', options: schema.enum.map((value) => ({ label: String(value), value: value as string | number | boolean | object | null | undefined })) }
    else if (schema.type === 'number') fields[name] = { type: 'number' }
    else if (schema.type === 'string' || schema.type === 'url') fields[name] = { type: 'text' }
  }
  return fields
}

// #530: a move button that reaches the end stays focusable, so a keyboard user keeps their place.
const moveButtonClass = 'flex-1 aria-disabled:cursor-not-allowed aria-disabled:opacity-50'

function useSelectedItemPosition() {
  const selectedItem = usePagePuck((s) => s.selectedItem)
  const appState = usePagePuck((s) => s.appState)
  const dispatch = usePagePuck((s) => s.dispatch)
  const getSelectorForId = usePagePuck((s) => s.getSelectorForId)
  const id = typeof selectedItem?.props.id === 'string' ? selectedItem.props.id : undefined
  const selector = id ? getSelectorForId(id) : undefined
  const zoneLength = selector?.zone
    ? appState.data.zones?.[selector.zone]?.length ?? appState.data.content.length
    : 0
  const index = selector?.index ?? -1

  const canMove = (delta: number) => index >= 0 && index + delta >= 0 && index + delta < zoneLength

  const move = (delta: number) => {
    if (!selector?.zone || !canMove(delta)) return
    dispatch({ type: 'reorder', sourceIndex: index, destinationIndex: index + delta, destinationZone: selector.zone })
    // Puck selects by position, so the selection has to follow the moved Component (#524).
    dispatch({ type: 'setUi', ui: { itemSelector: { index: index + delta, zone: selector.zone } } })
  }

  return { selectedItem, selector, index, dispatch, canMove, move }
}

function ComponentPreview({ definition, props, emptyLabel }: {
  definition: ComponentDefinition
  props: Record<string, unknown>
  emptyLabel: string
}) {
  const { locale } = useLocale()
  if (definition.component === 'text') {
    const text = readerText(props.text, locale) || emptyLabel
    const level = typeof props.headingLevel === 'number' && props.headingLevel >= 1 && props.headingLevel <= 6
      ? props.headingLevel : 0
    return level > 0 ? createElement(`h${level}`, null, text) : <p>{text}</p>
  }
  const Icon = componentIcon(definition.component)
  const detail = [readerText(props.label, locale), props.entity, props.form, props.report]
    .find((value): value is string => typeof value === 'string' && value.length > 0)
  return (
    <div className="egx-page-placeholder">
      <span className="egx-page-placeholder-icon" aria-hidden="true">
        <Icon className="size-4" />
      </span>
      <div className="egx-page-placeholder-body">
        <strong>{definition.label}</strong>
        {detail && <span>{detail}</span>}
      </div>
    </div>
  )
}

function ComponentCard({ id, definition, props, emptyLabel }: {
  id?: string
  definition: ComponentDefinition
  props: Record<string, unknown>
  emptyLabel: string
}) {
  const isSelected = usePagePuck((s) => Boolean(id && s.selectedItem?.props.id === id))
  return (
    <div
      className="egx-page-component"
      data-testid={`canvas-${id ?? definition.component}`}
      data-component={definition.component}
      data-selected={isSelected ? 'true' : undefined}
    >
      <ComponentPreview definition={definition} props={props} emptyLabel={emptyLabel} />
    </div>
  )
}

function CanvasRoot({ children }: { children?: ReactNode }) {
  const { t } = useLocale()
  const isEmpty = usePagePuck((s) => !s.appState?.data?.content?.length)
  return (
    <div className="egx-page-root" data-empty={isEmpty ? 'true' : undefined}>
      {children}
      {isEmpty && (
        <div className="egx-page-empty">
          <div className="egx-page-empty-badge" aria-hidden="true">
            <LayersIcon className="size-5" />
          </div>
          <p className="egx-page-empty-title">{t('page.canvasEmptyTitle')}</p>
          <p className="egx-page-empty-hint">{t('page.canvasEmptyHint')}</p>
        </div>
      )}
    </div>
  )
}

function CanvasActionBar({ label, children, parentAction, dragHandle }: {
  label?: string
  children: ReactNode
  parentAction: ReactNode
  dragHandle?: ReactNode
}) {
  const { t } = useLocale()
  const { canMove, move } = useSelectedItemPosition()
  return (
    <ActionBar>
      <ActionBar.Group>
        {parentAction}
        {label && <ActionBar.Label label={label} />}
      </ActionBar.Group>
      <ActionBar.Group>
        {/* #530: not Puck's own action, whose disabled button drops the keyboard focus. */}
        <button type="button" className="egx-page-move" title={t('page.moveUp')} aria-label={t('page.moveUp')}
          aria-disabled={!canMove(-1)} onClick={(event) => { event.stopPropagation(); move(-1) }}>
          <ArrowUpIcon className="size-3.5" aria-hidden="true" />
        </button>
        <button type="button" className="egx-page-move" title={t('page.moveDown')} aria-label={t('page.moveDown')}
          aria-disabled={!canMove(1)} onClick={(event) => { event.stopPropagation(); move(1) }}>
          <ArrowDownIcon className="size-3.5" aria-hidden="true" />
        </button>
        {children}
      </ActionBar.Group>
      {dragHandle && <ActionBar.Group>{dragHandle}</ActionBar.Group>}
    </ActionBar>
  )
}

function Palette({ components }: { components: ComponentDefinition[] }) {
  const { t } = useLocale()
  return (
    <aside data-testid="page-drawer" data-side="start" className="egx-page-drawer" aria-label={t('page.components')}>
      <div className="egx-page-panel-header">
        <h3 className={sectionHeadingClass}>{t('page.components')}</h3>
        <span className="egx-page-panel-count egx-tabular" aria-hidden="true">{components.length}</span>
      </div>
      <Drawer>
        {components.map((definition) => {
          const Icon = componentIcon(definition.component)
          return (
            <Drawer.Item key={definition.component} name={definition.component} label={definition.label}>
              {() => (
                <div className="egx-page-palette-item">
                  <span className="egx-page-palette-icon" aria-hidden="true">
                    <Icon className="size-4" />
                  </span>
                  <span className="egx-page-palette-label">{definition.label}</span>
                  <span className="egx-page-palette-grip" aria-hidden="true">
                    <GripVerticalIcon className="size-3.5" />
                  </span>
                </div>
              )}
            </Drawer.Item>
          )
        })}
      </Drawer>
    </aside>
  )
}

/** One text in both languages. An older single text fills both until one is changed. */
function LocalisedTextField({ name, label, value, disabled, onChange }: {
  name: string
  label: string
  value: unknown
  disabled?: boolean
  onChange: (value: LocalisedText) => void
}) {
  const { t } = useLocale()
  const text = readLocalisedText(value)
  return (
    <>
      {([['ar', 'page.inArabic'], ['en', 'page.inEnglish']] as const).map(([language, key]) => (
        <label key={language} className="flex flex-col gap-1.5">
          <span className={sectionHeadingClass}>{t(key).replace('{label}', label)}</span>
          <Input type="text" name={`${name}.${language}`} disabled={disabled} value={text[language]}
            dir={languageInfo[language].direction} lang={languageInfo[language].tag}
            onChange={(event) => onChange({ ...text, [language]: event.target.value })} />
        </label>
      ))}
    </>
  )
}

/** The header of each Grid column in both languages, next to the JSON that holds the columns. */
function ColumnHeaderFields({ columns, disabled, onChange }: {
  columns: unknown[]
  disabled: boolean
  onChange: (columns: unknown[]) => void
}) {
  const { t } = useLocale()
  if (!columns.some((column) => isRecord(column) && typeof column.field === 'string')) return null
  return (
    <fieldset className="flex flex-col gap-3">
      <legend className={cn(sectionHeadingClass, 'mb-1.5')}>{t('page.columnHeaders')}</legend>
      {columns.map((column, index) => isRecord(column) && typeof column.field === 'string' && (
        <LocalisedTextField key={index} name={`columns.${index}.header`} disabled={disabled}
          label={t('page.columnHeader').replace('{field}', column.field)} value={column.header}
          onChange={(header) => onChange(columns.map((current, position) => (position === index ? { ...column, header } : current)))} />
      ))}
      <p className="text-xs text-muted-foreground">{t('page.otherLanguageHint')}</p>
    </fieldset>
  )
}

// The registry only knows these props as arrays, so they are edited as JSON; Publish validates
// them again on the server. Invalid text never reaches the Draft and blocks Save.
function ArrayPropField({ name, label, value, onChange, onInvalid }: {
  name: string
  label: string
  value: unknown
  onChange: (value: unknown[]) => void
  onInvalid: (name: string, invalid: boolean) => void
}) {
  const { t } = useLocale()
  const id = useId()
  const [text, setText] = useState(() => JSON.stringify(Array.isArray(value) ? value : [], null, 2))
  const [invalid, setInvalid] = useState(false)

  function edit(next: string) {
    setText(next)
    let parsed: unknown
    try {
      parsed = JSON.parse(next)
    } catch {
      parsed = undefined
    }
    setInvalid(!Array.isArray(parsed))
    onInvalid(name, !Array.isArray(parsed))
    if (Array.isArray(parsed)) onChange(parsed)
  }

  // Leaving the field drops its invalid text, so Save applies to the last valid value again.
  useEffect(() => () => onInvalid(name, false), [name, onInvalid])

  return (
    <div className="flex flex-col gap-1.5">
      <div className="flex items-center justify-between gap-2">
        <label htmlFor={id} className={sectionHeadingClass}>{label}</label>
        <Badge variant="secondary" className="egx-tabular">
          {t('page.arrayItems').replace('{count}', String(Array.isArray(value) ? value.length : 0))}
        </Badge>
      </div>
      <Textarea id={id} name={name} dir={direction('en')} spellCheck={false} className="font-mono text-xs md:text-xs"
        value={text} aria-invalid={invalid} aria-describedby={invalid ? `${id}-error` : undefined}
        onChange={(event) => edit(event.target.value)} />
      {invalid && <p id={`${id}-error`} role="alert" className="text-xs text-destructive">{t('page.arrayInvalid')}</p>}
      {name === 'columns' && (
        <ColumnHeaderFields columns={Array.isArray(value) ? value : []} disabled={invalid}
          onChange={(columns) => edit(JSON.stringify(columns, null, 2))} />
      )}
    </div>
  )
}

function PropertyPanel({ components, onInvalid }: {
  components: ComponentDefinition[]
  onInvalid: (name: string, invalid: boolean) => void
}) {
  const { t } = useLocale()
  const { selectedItem, selector, index, dispatch, canMove, move } = useSelectedItemPosition()
  const definition = components.find((entry) => entry.component === selectedItem?.type)

  const update = (name: string, value: unknown) => {
    if (!selectedItem || !selector?.zone || index < 0) return
    dispatch({
      type: 'replace',
      destinationIndex: index,
      destinationZone: selector.zone,
      data: { ...selectedItem, props: { ...selectedItem.props, [name]: value } },
    })
  }

  const propEntries = definition
    ? Object.entries(definition.props.properties).filter(([name]) => !forbiddenProps.has(name))
    : []
  const editableEntries = propEntries.filter(([, schema]) => schema.type !== 'array')
  const arrayEntries = propEntries.filter(([, schema]) => schema.type === 'array')
  const SelectedIcon = definition ? componentIcon(definition.component) : null

  return (
    <aside data-testid="page-properties" className="egx-page-properties" aria-label={t('page.properties')}>
      <div className="egx-page-panel-header">
        <h3 className={sectionHeadingClass}>{t('page.properties')}</h3>
      </div>
      {!selectedItem || !definition ? (
        <div className="egx-page-properties-empty">
          <div className="egx-page-empty-badge" aria-hidden="true">
            <SlidersHorizontalIcon className="size-4" />
          </div>
          <p className="text-sm font-medium text-pretty text-foreground">{t('page.noSelection')}</p>
          <p className="text-xs text-pretty text-muted-foreground">{t('page.noSelectionHint')}</p>
        </div>
      ) : (
        <>
          <div className="egx-page-properties-selected">
            {SelectedIcon && (
              <span className="egx-page-palette-icon egx-page-palette-icon--active" aria-hidden="true">
                <SelectedIcon className="size-4" />
              </span>
            )}
            <div className="min-w-0 flex-1">
              <div className="truncate text-sm font-semibold text-foreground">{definition.label}</div>
              <div className="truncate font-mono text-[0.6875rem] text-muted-foreground">{definition.component}</div>
            </div>
          </div>

          <div className="egx-page-component-actions">
            <Button size="sm" variant="outline" type="button" className={moveButtonClass}
              aria-label={`${t('page.moveUp')}: ${definition.label}`}
              aria-disabled={!canMove(-1)} onClick={() => move(-1)}>
              <ArrowUpIcon className="size-3.5" aria-hidden="true" />
              <span>{t('page.moveUp')}</span>
            </Button>
            <Button size="sm" variant="outline" type="button" className={moveButtonClass}
              aria-label={`${t('page.moveDown')}: ${definition.label}`}
              aria-disabled={!canMove(1)} onClick={() => move(1)}>
              <ArrowDownIcon className="size-3.5" aria-hidden="true" />
              <span>{t('page.moveDown')}</span>
            </Button>
          </div>

          {propEntries.length === 0 ? (
            <p className="rounded-lg border border-border/80 bg-muted/40 p-3 text-xs text-pretty text-muted-foreground">
              {t('page.noFieldsHint')}
            </p>
          ) : (
            <div className="egx-page-field-groups">
              {editableEntries.length > 0 && (
                <div className="egx-page-field-group">
                  {editableEntries.map(([name, schema]) => {
                    const value = selectedItem.props[name]
                    const fieldLabel = propLabelKeys[name] ? t(propLabelKeys[name]) : name
                    if (schema.enum) {
                      return (
                        <label key={name} className="flex flex-col gap-1.5">
                          <span className={sectionHeadingClass}>{fieldLabel}</span>
                          <select className={selectControlClass} name={name} aria-label={fieldLabel} value={String(value ?? '')}
                            onChange={(event) => update(name, schema.type === 'number' ? Number(event.target.value) : event.target.value)}>
                            {schema.enum.map((option) => <option key={String(option)} value={String(option)}>{String(option)}</option>)}
                          </select>
                        </label>
                      )
                    }
                    if (schema.type === 'number') {
                      return (
                        <label key={name} className="flex flex-col gap-1.5">
                          <span className={sectionHeadingClass}>{fieldLabel}</span>
                          <Input type="number" name={name} aria-label={fieldLabel} value={typeof value === 'number' ? value : ''}
                            onChange={(event) => update(name, event.target.value === '' ? undefined : Number(event.target.value))} />
                        </label>
                      )
                    }
                    if (schema.type === 'localisedText') {
                      return (
                        <LocalisedTextField key={name} name={name} label={fieldLabel} value={value}
                          onChange={(text) => update(name, text)} />
                      )
                    }
                    if (schema.type === 'string' || schema.type === 'url') {
                      return (
                        <label key={name} className="flex flex-col gap-1.5">
                          <span className={sectionHeadingClass}>{fieldLabel}</span>
                          <Input type="text" name={name} aria-label={fieldLabel} value={typeof value === 'string' ? value : ''}
                            onChange={(event) => update(name, event.target.value)} />
                        </label>
                      )
                    }
                    return null
                  })}
                </div>
              )}

              {arrayEntries.length > 0 && (
                <div className="egx-page-field-group egx-page-field-group--secondary">
                  {arrayEntries.map(([name]) => (
                    <ArrayPropField key={`${String(selectedItem.props.id)}.${name}`} name={name}
                      label={propLabelKeys[name] ? t(propLabelKeys[name]) : name}
                      value={selectedItem.props[name]}
                      onChange={(value) => update(name, value)}
                      onInvalid={onInvalid} />
                  ))}
                </div>
              )}
            </div>
          )}
        </>
      )}
    </aside>
  )
}

// The text of the Runtime's links to this Page (#508); optional.
function PageTitleInputs({ title, disabled, onChange }: {
  title: LocalisedText
  disabled?: boolean
  onChange?: (title: LocalisedText) => void
}) {
  const { t } = useLocale()
  const id = useId()
  return (
    <div className="space-y-2 rounded-xl border border-border bg-card px-4 py-3 shadow-[var(--shadow-xs)]">
      <div className="grid gap-4 sm:grid-cols-2">
        {([['ar', 'page.titleAr'], ['en', 'page.titleEn']] as const).map(([language, label]) => (
          <div key={language} className="space-y-1.5">
            <label htmlFor={`${id}-${language}`} className="text-sm font-medium">{t(label)}</label>
            <Input id={`${id}-${language}`} dir={languageInfo[language].direction} lang={languageInfo[language].tag}
              aria-describedby={`${id}-hint`} disabled={disabled} value={title[language]}
              onChange={(event) => onChange?.({ ...title, [language]: event.target.value })} />
          </div>
        ))}
      </div>
      <p id={`${id}-hint`} className="text-xs text-muted-foreground">{t('page.titleHint')}</p>
    </div>
  )
}

// Publish gives exactly these roles `read` on the Page. A stored role that is not in the
// Application stays on screen, so saving neither drops nor hides it.
function PageRoles({ stored, roles, appRoles, disabled, onChange }: {
  stored: string[]
  roles: string[]
  appRoles: AppRoles
  disabled?: boolean
  onChange?: (roles: string[]) => void
}) {
  const { t } = useLocale()
  const known = Array.isArray(appRoles) ? appRoles : undefined
  const choices = [...new Set([...(known ?? []), ...stored, ...roles])]
  return (
    <div className="space-y-3 rounded-xl border border-border bg-card px-4 py-3 shadow-[var(--shadow-xs)]">
      <fieldset>
        <legend className="mb-1 text-sm font-semibold">{t('page.roles')}</legend>
        <div className="flex flex-wrap gap-x-6">
          {choices.map((role) => (
            <label key={role} className="flex min-h-8 max-md:min-h-11 flex-wrap items-center gap-2 text-sm">
              <Checkbox checked={roles.includes(role)} disabled={disabled}
                onCheckedChange={(checked) => onChange?.(checked === true
                  ? [...roles, role] : roles.filter((entry) => entry !== role))} />
              <bdi className="break-all">{role}</bdi>
              {known && !known.includes(role) && <Badge variant="warning">{t('page.rolesUnknown')}</Badge>}
            </label>
          ))}
        </div>
        {known && choices.length === 0 && <p className="text-sm text-muted-foreground">{t('page.rolesEmpty')}</p>}
      </fieldset>
      {appRoles === 'failed' && (
        <Alert variant="destructive"><AlertDescription>{t('page.rolesLoadFailed')}</AlertDescription></Alert>
      )}
      {roles.length === 0 && (
        <Alert variant="warning"><AlertDescription>{t('page.noRoles')}</AlertDescription></Alert>
      )}
    </div>
  )
}

// What a save would store, in one comparable text. The order of the roles does not matter.
function snapshot(data: Data, components: ComponentDefinition[], title: LocalisedText, roles: readonly string[]): string {
  return JSON.stringify([fromPuck(data, components), title, [...roles].sort()])
}

export function PageEditor({
  page,
  revision,
  components,
  theme,
  hasActive = true,
  definitionLabel,
  appRoles = 'loading',
  onSave,
  onDiscard,
  onDelete,
  onDirtyChange,
}: PageEditorProps) {
  const { t, locale, dir } = useLocale()
  const [data, setData] = useState<Data>(() => toPuck(page))
  const [title, setTitle] = useState(() => readLocalisedText(page.root.props.title))
  const [roles, setRoles] = useState(page.roles)
  const [currentRevision, setCurrentRevision] = useState(revision)
  const [width, setWidth] = useState<number>(1200)
  const [saving, setSaving] = useState(false)
  const [notice, setNotice] = useState('')
  const [pendingAction, setPendingAction] = useState<DraftActionMode | null>(null)
  const actionButtonRef = useRef<HTMLButtonElement | null>(null)
  const latest = useRef(data)
  const [invalidProps, setInvalidProps] = useState<readonly string[]>([])
  const markInvalid = useCallback((name: string, invalid: boolean) => setInvalidProps((current) =>
    current.includes(name) === invalid ? current
      : invalid ? [...current, name] : current.filter((entry) => entry !== name)), [])
  const blocked = invalidProps.length > 0
  const [savedSnapshot, setSavedSnapshot] = useState(() => snapshot(data, components, title, roles))
  // #530: text that is not a valid list yet is an edit too.
  useUnsavedWarning(blocked || snapshot(data, components, title, roles) !== savedSnapshot, onDirtyChange)
  const emptyLabel = t('page.emptyText')
  const activeBreakpoint = breakpoints.find((bp) => bp.width === width) ?? breakpoints[0]
  const puckOverrides = useMemo(() => ({ actionBar: CanvasActionBar }), [])
  const config = useMemo(() => ({
    root: {
      render: ({ children }: { children?: ReactNode }) => <CanvasRoot>{children}</CanvasRoot>,
    },
    components: Object.fromEntries(components.map((definition) => [
      definition.component,
      {
        label: definition.label,
        fields: toPuckFields(definition),
        defaultProps: defaultPropsFor(definition),
        render: ({ id, ...props }: Record<string, unknown>) => (
          <ComponentCard id={typeof id === 'string' ? id : undefined} definition={definition} props={props} emptyLabel={emptyLabel} />
        ),
      },
    ])),
  }) as Config, [components, emptyLabel])

  const issues = checkPage({ ...fromPuck(data, components), roles }, theme, locale)

  async function save() {
    if (issues.length > 0 || blocked || saving) return
    setSaving(true)
    setNotice('')
    try {
      const next = { ...fromPuck(latest.current, components), roles }
      const sent = snapshot(latest.current, components, title, roles)
      if (title.ar.trim() || title.en.trim()) next.root.props.title = title
      else delete next.root.props.title
      const result = await onSave(next, currentRevision)
      if ('conflict' in result) {
        setNotice(t('page.conflict').replace('{revision}', String(result.conflict)))
        return
      }
      setCurrentRevision(result.revision)
      setSavedSnapshot(sent)
      setNotice(t('studio.saved'))
    } catch {
      setNotice(t('studio.saveFailed'))
    } finally {
      setSaving(false)
    }
  }

  async function confirmDiscard() {
    setSaving(true)
    try {
      const restored = toPuck(page)
      latest.current = restored
      setData(restored)
      setTitle(readLocalisedText(page.root.props.title))
      setRoles(page.roles)
      setNotice('')
      await Promise.resolve(onDiscard())
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  async function confirmDelete() {
    if (!onDelete) return
    setSaving(true)
    setNotice('')
    try {
      const error = await onDelete()
      if (error) setNotice(error)
      else setNotice(t('studio.deleteSuccess'))
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  return (
    <div dir={dir} lang={locale} data-testid="page-editor" className="egx-page-editor"
      style={{ ...themeVariables(theme), '--puck-font-family': theme.font } as CSSProperties}>
      <div className="egx-page-toolbar">
        <div
          className="egx-page-breakpoints inline-flex items-center rounded-full border border-border bg-muted/70 p-0.5 text-xs font-medium"
          role="group"
          aria-label={t('page.breakpoints')}
        >
          {breakpoints.map(({ key, testId, width: bpWidth, labelKey, Icon }) => {
            const active = width === bpWidth
            return (
              <button
                key={key}
                type="button"
                data-testid={testId}
                aria-pressed={active}
                onClick={() => setWidth(bpWidth)}
                className={cn(
                  'inline-flex h-8 max-md:min-h-11 cursor-pointer items-center gap-1.5 rounded-full px-3 text-xs font-medium transition-[background-color,color,box-shadow] duration-150 outline-none',
                  'focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
                  active
                    ? 'bg-card text-foreground shadow-[var(--shadow-xs)] ring-1 ring-border/70'
                    : 'text-muted-foreground hover:text-foreground',
                )}
              >
                <Icon className={cn('size-3.5', active && 'text-primary')} aria-hidden="true" />
                <span>{t(labelKey)}</span>
              </button>
            )
          })}
        </div>
        <Badge variant="outline" className="h-8 gap-1.5 px-2.5 egx-tabular">
          <span aria-hidden="true" className="size-1.5 rounded-full bg-[var(--gold)]" />
          <span>{t('studio.draftRevision').replace('{revision}', String(currentRevision))}</span>
        </Badge>
      </div>
      {notice && (
        <Alert variant={notice === t('studio.saved') || notice === t('studio.deleteSuccess') ? 'success' : 'destructive'}>
          <AlertDescription role="status" aria-live="polite">{notice}</AlertDescription>
        </Alert>
      )}
      {issues.length > 0 && (
        <Alert variant="destructive" data-testid="a11y-issues">
          <AlertDescription>
            <ul className="list-disc space-y-1 ps-5">
              {issues.map((issue) => <li key={`${issue.code}:${issue.message}`}>{issue.message}</li>)}
            </ul>
          </AlertDescription>
        </Alert>
      )}
      <PageTitleInputs title={title} onChange={setTitle} />
      <PageRoles stored={page.roles} roles={roles} appRoles={appRoles} onChange={setRoles} />
      <Puck config={config} data={data} overrides={puckOverrides} onChange={(next) => { latest.current = next; setData(next) }}
        iframe={{ enabled: false }} height="auto">
        <div className="egx-page-editor-body">
          <Palette components={components} />
          <div className="egx-page-stage">
            <div data-testid="preview-canvas" data-breakpoint={activeBreakpoint.key} className="egx-page-preview" style={{ inlineSize: width }}>
              <div className="egx-page-device-chrome" aria-hidden="true">
                <div className="egx-page-device-dots">
                  <span /><span /><span />
                </div>
                <span className="egx-page-device-notch" />
                <span className="egx-page-device-pill egx-tabular">
                  {t(activeBreakpoint.labelKey)} · {width}px
                </span>
              </div>
              <div className="egx-page-device-viewport">
                <Puck.Preview />
              </div>
              <div className="egx-page-device-home" aria-hidden="true" />
            </div>
          </div>
          <PropertyPanel components={components} onInvalid={markInvalid} />
        </div>
      </Puck>
      <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-md">
        <p className="text-xs text-muted-foreground">{t('studio.unsavedHint')}</p>
        <div className="egx-page-actions">
          {hasActive ? (
            <Button ref={actionButtonRef} variant="outline" type="button" onClick={() => setPendingAction('discard')} disabled={saving}>
              <RotateCcwIcon className="size-4" aria-hidden="true" />
              <span>{t('studio.discard')}</span>
            </Button>
          ) : (
            <Button ref={actionButtonRef} variant="destructive" type="button" onClick={() => setPendingAction('delete')} disabled={saving}>
              <Trash2Icon className="size-4" aria-hidden="true" />
              <span>{t('studio.deleteDraft')}</span>
            </Button>
          )}
          <Button type="button" onClick={() => void save()} disabled={issues.length > 0 || blocked || saving} loading={saving}>
            <SaveIcon className="size-4" aria-hidden="true" />
            <span>{t('studio.saveDraft')}</span>
          </Button>
        </div>
      </div>
      <DeleteDraftDialog
        open={pendingAction !== null}
        mode={pendingAction ?? 'discard'}
        definitionLabel={definitionLabel}
        busy={saving}
        triggerRef={actionButtonRef}
        onOpenChange={(open) => {
          if (!open && !saving) setPendingAction(null)
        }}
        onConfirm={() => {
          void (pendingAction === 'discard' ? confirmDiscard() : confirmDelete())
        }}
      />
    </div>
  )
}

export interface PageDefinitionEditorProps {
  application: string
  definitionKey: string
  theme?: ThemeTokens
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

export function PageDefinitionEditor({ application, definitionKey, theme = defaultTheme, onSaved, onDeleted, onDirtyChange }: PageDefinitionEditorProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/Page/${encodeURIComponent(definitionKey)}`
  const [loaded, setLoaded] = useState<{ page: PageDefinition; revision: number; generation: number } | null>(null)
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)
  const [canEdit, setCanEdit] = useState(true)
  const [hasActive, setHasActive] = useState(false)
  const [appRoles, setAppRoles] = useState<AppRoles>('loading')

  useEffect(() => {
    const controller = new AbortController()
    void listAppDefinitions(application, controller.signal)
      .then((definitions) => definitions.filter((item) => item.kind === 'RolePermissions').map((item) => item.key).sort())
      .catch(() => 'failed' as const)
      .then((result) => { if (!controller.signal.aborted) setAppRoles(result) })
    return () => controller.abort()
  }, [application])

  useEffect(() => {
    let active = true
    void (async () => {
      const response = await fetch(url, { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 401) {
        setLoadError({ key: 'studio.signIn' })
        return
      }
      if (response.status === 404) {
        setHasActive(false)
        setLoaded({ page: emptyPage, revision: 0, generation: 0 })
        return
      }
      if (!response.ok) {
        setLoadError({ key: 'studio.loadFailed', detail: `${response.status}` })
        return
      }
      const body: unknown = await response.json()
      const raw = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
        ? body.content : undefined
      const parsed: unknown = raw !== undefined ? JSON.parse(raw) : undefined
      if (!isPageDefinition(parsed)) throw new Error('invalid_schema')
      const editable = typeof body !== 'object' || body === null || !('canEdit' in body) || body.canEdit === true
      if (editable) {
        const published = await fetch(`${url}/active`, { credentials: 'same-origin' }).catch(() => undefined)
        if (!active) return
        setHasActive(published?.ok === true)
      }
      setLoaded({
        page: parsed,
        revision: typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
          ? body.revision : 0,
        generation: 0,
      })
      setCanEdit(editable)
    })().catch((error: unknown) => {
      if (!active) return
      setLoadError({ key: error instanceof Error && error.message === 'invalid_schema' ? 'studio.invalidSchema' : 'studio.loadFailed' })
    })
    return () => { active = false }
  }, [url])

  async function save(next: PageDefinition, expectedRevision: number) {
    const response = await fetch(url, {
      method: 'PUT',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
      body: JSON.stringify({ content: JSON.stringify(next), expectedRevision }),
    })
    if (response.status === 409) {
      const body: unknown = await response.json().catch(() => undefined)
      const current = typeof body === 'object' && body !== null && 'currentRevision' in body && typeof body.currentRevision === 'number'
        ? body.currentRevision : expectedRevision + 1
      return { conflict: current }
    }
    if (!response.ok) throw new Error(`save_failed_${response.status}`)
    const body: unknown = await response.json()
    const nextRevision = typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
      ? body.revision : expectedRevision + 1
    setLoaded((previous) => previous && { ...previous, page: next, revision: nextRevision })
    onSaved?.()
    return { revision: nextRevision }
  }

  async function discard() {
    if (!loaded) return
    const published = await fetch(`${url}/active`, { credentials: 'same-origin' }).catch(() => undefined)
    if (!published?.ok) return
    const body: unknown = await published.json()
    const content = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
      ? body.content : undefined
    if (content === undefined) return
    const parsed: unknown = JSON.parse(content)
    if (!isPageDefinition(parsed)) return
    const result = await save(parsed, loaded.revision)
    if ('revision' in result) {
      setLoaded((previous) => previous && { ...previous, generation: previous.generation + 1 })
    }
  }

  async function deleteDraft(): Promise<string | null> {
    try {
      const response = await fetch(url, {
        method: 'DELETE',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (response.status === 404) {
        const body: unknown = await response.json().catch(() => undefined)
        const errorCode = typeof body === 'object' && body !== null && 'error' in body ? body.error : undefined
        return errorCode === 'unknown_application' ? `${t('studio.deleteFailed')} (404)` : t('studio.noDraft')
      }
      if (!response.ok) return `${t('studio.deleteFailed')} (${response.status})`
      onDeleted?.()
      return null
    } catch {
      return t('studio.deleteFailed')
    }
  }

  if (loadError) return <Alert variant="destructive"><AlertDescription>{t(loadError.key)}{loadError.detail ? ` (${loadError.detail})` : ''}</AlertDescription></Alert>
  if (!loaded) return <div role="status" aria-label={t('common.loading')} className="space-y-3"><p className="text-sm text-muted-foreground">{t('common.loading')}</p><Skeleton aria-hidden="true" className="h-64 w-full" /></div>
  if (!canEdit) return (
    <div className="space-y-3">
      <Alert variant="info"><AlertDescription>{t('studio.readOnly')}</AlertDescription></Alert>
      <PageTitleInputs title={readLocalisedText(loaded.page.root.props.title)} disabled />
      <PageRoles stored={loaded.page.roles} roles={loaded.page.roles} appRoles={appRoles} disabled />
    </div>
  )
  return (
    <PageEditor key={loaded.generation} page={loaded.page} revision={loaded.revision}
      components={builtInComponents} theme={theme} hasActive={hasActive} definitionLabel={`Page · ${definitionKey}`} appRoles={appRoles}
      onSave={save} onDiscard={discard} onDelete={deleteDraft} onDirtyChange={onDirtyChange} />
  )
}
