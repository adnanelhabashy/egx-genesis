import '@puckeditor/core/no-external.css'
import { createUsePuck, Drawer, Puck, type Config, type Data, type Fields } from '@puckeditor/core'
import { createElement, useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { csrfToken } from '../csrf'
import { defaultTheme, themeVariables, type ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { builtInComponents, isPageDefinition, type ComponentDefinition, type PageDefinition } from '../runtime/pageSchema'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Skeleton } from '../ui/components/skeleton'
import { forbiddenProps, fromPuck, toPuck } from './pageAdapter'
import { checkPage } from './pageA11y'
import './pageEditor.css'

const editorControlClass = 'h-9 w-full rounded-md border border-input bg-background px-2 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:opacity-50'

const usePagePuck = createUsePuck()

const breakpoints = [
  { key: 'desktop', testId: 'preview-desktop', width: 1200, labelKey: 'page.desktop' },
  { key: 'tablet', testId: 'preview-tablet', width: 768, labelKey: 'page.tablet' },
  { key: 'mobile', testId: 'preview-mobile', width: 375, labelKey: 'page.mobile' },
] as const satisfies readonly { key: string; testId: string; width: number; labelKey: StringKey }[]

const propLabelKeys: Record<string, StringKey> = {
  text: 'page.prop.text',
  headingLevel: 'page.prop.headingLevel',
  url: 'page.prop.url',
  label: 'page.prop.label',
  entity: 'page.prop.entity',
  columns: 'page.prop.columns',
  filters: 'page.prop.filters',
  form: 'page.prop.form',
  aggregate: 'page.prop.aggregate',
  valueField: 'page.prop.valueField',
  groupBy: 'page.prop.groupBy',
  chartType: 'page.prop.chartType',
  report: 'page.prop.report',
}

const emptyPage: PageDefinition = { root: { component: 'page', props: {} }, components: {}, roles: [] }

export interface PageEditorProps {
  page: PageDefinition
  revision: number
  components: ComponentDefinition[]
  theme: ThemeTokens
  onSave: (page: PageDefinition, expectedRevision: number) =>
    Promise<{ revision: number } | { conflict: number }>
  onDiscard: () => void
}

function defaultPropsFor(definition: ComponentDefinition): Record<string, unknown> {
  const props: Record<string, unknown> = {}
  for (const [name, schema] of Object.entries(definition.props.properties)) {
    if (forbiddenProps.has(name)) continue
    if (name === 'headingLevel') props[name] = 2
    else if (schema.enum) props[name] = schema.enum[0]
    else if (schema.type === 'number') props[name] = 0
    else if (schema.type === 'array') props[name] = []
    else props[name] = ''
  }
  return props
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

function ComponentPreview({ definition, props, emptyLabel }: {
  definition: ComponentDefinition
  props: Record<string, unknown>
  emptyLabel: string
}) {
  if (definition.component === 'text') {
    const text = typeof props.text === 'string' && props.text.length > 0 ? props.text : emptyLabel
    const level = typeof props.headingLevel === 'number' && props.headingLevel >= 1 && props.headingLevel <= 6
      ? props.headingLevel : 0
    return level > 0 ? createElement(`h${level}`, null, text) : <p>{text}</p>
  }
  const detail = [props.label, props.entity, props.form, props.report]
    .find((value): value is string => typeof value === 'string' && value.length > 0)
  return (
    <div className="egx-page-placeholder">
      <strong>{definition.label}</strong>
      {detail && <span>{detail}</span>}
    </div>
  )
}

function ComponentCard({ id, definition, props, emptyLabel }: {
  id?: string
  definition: ComponentDefinition
  props: Record<string, unknown>
  emptyLabel: string
}) {
  return (
    <div className="egx-page-component" data-testid={`canvas-${id ?? definition.component}`} data-component={definition.component}>
      <ComponentPreview definition={definition} props={props} emptyLabel={emptyLabel} />
    </div>
  )
}

function Palette({ components }: { components: ComponentDefinition[] }) {
  const { t } = useLocale()
  return (
    <aside data-testid="page-drawer" data-side="start" className="egx-page-drawer" aria-label={t('page.components')}>
      <h3 className="mb-2 text-sm font-semibold">{t('page.components')}</h3>
      <Drawer>
        {components.map((definition) => (
          <Drawer.Item key={definition.component} name={definition.component} label={definition.label} />
        ))}
      </Drawer>
    </aside>
  )
}

function PropertyPanel({ components }: { components: ComponentDefinition[] }) {
  const { t } = useLocale()
  const selectedItem = usePagePuck((s) => s.selectedItem)
  const appState = usePagePuck((s) => s.appState)
  const dispatch = usePagePuck((s) => s.dispatch)
  const getSelectorForId = usePagePuck((s) => s.getSelectorForId)
  const definition = components.find((entry) => entry.component === selectedItem?.type)
  const id = typeof selectedItem?.props.id === 'string' ? selectedItem.props.id : undefined
  const selector = id ? getSelectorForId(id) : undefined
  const zoneLength = selector?.zone
    ? appState.data.zones?.[selector.zone]?.length ?? appState.data.content.length
    : 0
  const index = selector?.index ?? -1

  const move = (delta: number) => {
    if (!selector?.zone || index < 0) return
    dispatch({ type: 'reorder', sourceIndex: index, destinationIndex: index + delta, destinationZone: selector.zone })
  }

  const update = (name: string, value: unknown) => {
    if (!selectedItem || !selector?.zone || index < 0) return
    dispatch({
      type: 'replace',
      destinationIndex: index,
      destinationZone: selector.zone,
      data: { ...selectedItem, props: { ...selectedItem.props, [name]: value } },
    })
  }

  return (
    <aside data-testid="page-properties" className="egx-page-properties" aria-label={t('page.properties')}>
      <h3 className="text-sm font-semibold">{t('page.properties')}</h3>
      {!selectedItem || !definition ? (
        <p className="text-sm text-muted-foreground">{t('page.noSelection')}</p>
      ) : (
        <>
          <div className="egx-page-component-actions">
            <Button size="sm" variant="outline" type="button" aria-label={`${t('page.moveUp')}: ${definition.label}`}
              disabled={index <= 0} onClick={() => move(-1)}>{t('page.moveUp')}</Button>
            <Button size="sm" variant="outline" type="button" aria-label={`${t('page.moveDown')}: ${definition.label}`}
              disabled={index < 0 || index >= zoneLength - 1} onClick={() => move(1)}>{t('page.moveDown')}</Button>
          </div>
          {Object.entries(definition.props.properties)
          .filter(([name]) => !forbiddenProps.has(name))
          .map(([name, schema]) => {
            const value = selectedItem.props[name]
            if (schema.enum) {
              return (
                <label key={name} className="flex flex-col gap-1 text-sm font-medium">
                  {propLabelKeys[name] ? t(propLabelKeys[name]) : name}
                  <select className={editorControlClass} name={name} aria-label={propLabelKeys[name] ? t(propLabelKeys[name]) : name} value={String(value ?? '')}
                    onChange={(event) => update(name, schema.type === 'number' ? Number(event.target.value) : event.target.value)}>
                    {schema.enum.map((option) => <option key={String(option)} value={String(option)}>{String(option)}</option>)}
                  </select>
                </label>
              )
            }
            if (schema.type === 'number') {
              return (
                <label key={name} className="flex flex-col gap-1 text-sm font-medium">
                  {propLabelKeys[name] ? t(propLabelKeys[name]) : name}
                  <input className={editorControlClass} type="number" name={name} aria-label={propLabelKeys[name] ? t(propLabelKeys[name]) : name} value={typeof value === 'number' ? value : ''}
                    onChange={(event) => update(name, event.target.value === '' ? undefined : Number(event.target.value))} />
                </label>
              )
            }
            if (schema.type === 'string' || schema.type === 'url') {
              return (
                <label key={name} className="flex flex-col gap-1 text-sm font-medium">
                  {propLabelKeys[name] ? t(propLabelKeys[name]) : name}
                  <input className={editorControlClass} type="text" name={name} aria-label={propLabelKeys[name] ? t(propLabelKeys[name]) : name} value={typeof value === 'string' ? value : ''}
                    onChange={(event) => update(name, event.target.value)} />
                </label>
              )
            }
            if (schema.type === 'array') {
              return <p key={name} className="text-sm text-muted-foreground">{propLabelKeys[name] ? t(propLabelKeys[name]) : name}: {t('page.arrayItems').replace('{count}', String(Array.isArray(value) ? value.length : 0))}</p>
            }
            return null
          })}
        </>
      )}
    </aside>
  )
}

export function PageEditor({ page, revision, components, theme, onSave, onDiscard }: PageEditorProps) {
  const { t, locale, dir } = useLocale()
  const [data, setData] = useState<Data>(() => toPuck(page))
  const [currentRevision, setCurrentRevision] = useState(revision)
  const [width, setWidth] = useState<number>(1200)
  const [saving, setSaving] = useState(false)
  const [notice, setNotice] = useState('')
  const latest = useRef(data)
  const emptyLabel = t('page.emptyText')
  const config = useMemo(() => ({
    root: {
      render: ({ children }: { children?: ReactNode }) => <div className="egx-page-root">{children}</div>,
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

  const issues = checkPage({ ...fromPuck(data, components), roles: page.roles }, theme, locale)

  async function save() {
    if (issues.length > 0 || saving) return
    setSaving(true)
    setNotice('')
    try {
      const result = await onSave({ ...fromPuck(latest.current, components), roles: page.roles }, currentRevision)
      if ('conflict' in result) {
        setNotice(t('page.conflict').replace('{revision}', String(result.conflict)))
        return
      }
      setCurrentRevision(result.revision)
      setNotice(t('studio.saved'))
    } catch {
      setNotice(t('studio.saveFailed'))
    } finally {
      setSaving(false)
    }
  }

  function discard() {
    const restored = toPuck(page)
    latest.current = restored
    setData(restored)
    setNotice('')
    onDiscard()
  }

  return (
    <div dir={dir} lang={locale} data-testid="page-editor" className="egx-page-editor"
      style={{ ...themeVariables(theme), '--puck-font-family': theme.font } as CSSProperties}>
      <div className="egx-page-toolbar">
        <div className="egx-page-breakpoints" role="group" aria-label={t('page.breakpoints')}>
          {breakpoints.map((breakpoint) => (
            <Button key={breakpoint.key} size="sm" variant={width === breakpoint.width ? 'default' : 'outline'}
              type="button" data-testid={breakpoint.testId}
              aria-pressed={width === breakpoint.width} onClick={() => setWidth(breakpoint.width)}>
              {t(breakpoint.labelKey)}
            </Button>
          ))}
        </div>
        <div className="egx-page-actions">
          <Button size="sm" type="button" onClick={() => void save()} disabled={issues.length > 0 || saving}>{t('studio.saveDraft')}</Button>
          <Button size="sm" variant="outline" type="button" onClick={discard} disabled={saving}>{t('studio.discard')}</Button>
        </div>
      </div>
      {notice && (
        <Alert>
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
      <Puck config={config} data={data} onChange={(next) => { latest.current = next; setData(next) }}
        iframe={{ enabled: false }} height="auto">
        <div className="egx-page-editor-body">
          <Palette components={components} />
          <div data-testid="preview-canvas" className="egx-page-preview" style={{ inlineSize: width, maxInlineSize: '100%' }}>
            <Puck.Preview />
          </div>
          <PropertyPanel components={components} />
        </div>
      </Puck>
    </div>
  )
}

export interface PageDefinitionEditorProps {
  application: string
  definitionKey: string
  theme?: ThemeTokens
  onSaved?: () => void
}

export function PageDefinitionEditor({ application, definitionKey, theme = defaultTheme, onSaved }: PageDefinitionEditorProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/Page/${encodeURIComponent(definitionKey)}`
  const [loaded, setLoaded] = useState<{ page: PageDefinition; revision: number; generation: number } | null>(null)
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)
  const [canEdit, setCanEdit] = useState(true)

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
      setLoaded({
        page: parsed,
        revision: typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
          ? body.revision : 0,
        generation: 0,
      })
      setCanEdit(typeof body !== 'object' || body === null || !('canEdit' in body) || body.canEdit === true)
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

  if (loadError) return <Alert variant="destructive"><AlertDescription>{t(loadError.key)}{loadError.detail ? ` (${loadError.detail})` : ''}</AlertDescription></Alert>
  if (!loaded) return <div role="status" aria-label={t('common.loading')} className="space-y-3"><p className="text-sm text-muted-foreground">{t('common.loading')}</p><Skeleton aria-hidden="true" className="h-64 w-full" /></div>
  if (!canEdit) return <Alert variant="destructive"><AlertDescription>{t('forms.saveForbidden')}</AlertDescription></Alert>
  return (
    <PageEditor key={loaded.generation} page={loaded.page} revision={loaded.revision}
      components={builtInComponents} theme={theme} onSave={save} onDiscard={discard} />
  )
}
