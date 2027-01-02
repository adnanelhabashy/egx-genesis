import { createElement, lazy, Suspense } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { ChartCard } from './ChartCard'
import Grid, {
  type GridColumn,
  type GridFilterSpec,
  type GridSortSpec,
} from './Grid'
import { KpiCard } from './KpiCard'
import TaskInbox from './TaskInbox'
import type { PageComponentRenderer } from './PageRenderer'
import { isRecord, readerText } from './pageSchema'
import type { Locale } from '../i18n/strings'

const ReportViewer = lazy(() => import('./ReportViewer'))
// Form.io is large; a Page without a Form does not load it.
const PageForm = lazy(() => import('./PageForm'))

const reportViewer: PageComponentRenderer = ({ report }) => (
  <Suspense fallback={null}>
    {typeof report === 'string' ? <PageReportViewer reportKey={report} /> : null}
  </Suspense>
)

function PageReportViewer({ reportKey }: { reportKey: string }) {
  const { locale } = useLocale()
  return <ReportViewer reportKey={reportKey} lang={locale} />
}

function safeHref(value: unknown): string | undefined {
  if (typeof value !== 'string' || value.length === 0) return undefined
  if (value.startsWith('/') && !value.startsWith('//')) return value
  if (/^https?:\/\//i.test(value)) return value
  return undefined
}

const text: PageComponentRenderer = ({ text, headingLevel }, { locale }) => {
  const content = readerText(text, locale)
  const level = typeof headingLevel === 'number' && Number.isInteger(headingLevel)
    && headingLevel >= 1 && headingLevel <= 6 ? headingLevel : 0
  return level > 0 ? createElement(`h${level}`, null, content) : <p>{content}</p>
}

const action: PageComponentRenderer = ({ label, url }, { locale }) => {
  const content = readerText(label, locale)
  const href = safeHref(url)
  return href
    ? <a href={href} className="text-primary underline-offset-4 hover:underline">{content}</a>
    : <span>{content}</span>
}

// A column without a header is not shown, as before (#101).
function toGridColumns(value: unknown, locale: Locale): GridColumn[] {
  return (Array.isArray(value) ? value : []).flatMap((column: unknown): GridColumn[] =>
    isRecord(column) && typeof column.field === 'string' && (typeof column.header === 'string' || isRecord(column.header))
      ? [{ ...column, field: column.field, header: readerText(column.header, locale) || column.field }]
      : [])
}

function isGridSort(value: unknown): value is GridSortSpec {
  return typeof value === 'object' && value !== null
    && 'field' in value && typeof value.field === 'string'
    && (!('descending' in value) || typeof value.descending === 'boolean')
}

// #504: Records refuses a blank filter (invalid_filter), so the Grid shows its error. Dropping
// a filter it cannot use would show more rows than the Page asks for.
const refusedFilter: GridFilterSpec = { field: '', op: '', value: '' }

function toGridFilter(value: unknown): GridFilterSpec {
  return typeof value === 'object' && value !== null
    && 'field' in value && typeof value.field === 'string'
    && 'op' in value && typeof value.op === 'string'
    && 'value' in value && ['string', 'number', 'boolean'].includes(typeof value.value)
    ? { field: value.field, op: value.op, value: String(value.value) }
    : refusedFilter
}

function navigate(path: string) {
  history.pushState(null, '', path)
  window.dispatchEvent(new PopStateEvent('popstate'))
}

function openRecord(entity: string, id: string) {
  navigate(`/records/${encodeURIComponent(entity)}/${encodeURIComponent(id)}`)
}

// #101: Grid row actions. Start uses #178's EntryPoint start route because there is no
// start-by-record route yet: the row's data is sent as the start's data, so it becomes a
// new Business Record under that Entry Point.
async function startWorkflow(entity: string, id: string) {
  const pointsResponse = await fetch('/api/runtime/entry-points', { credentials: 'same-origin' })
  if (!pointsResponse.ok) throw new Error('Could not load Entry Points.')
  const pointsBody: unknown = await pointsResponse.json()
  const items = typeof pointsBody === 'object' && pointsBody !== null
    && 'items' in pointsBody && Array.isArray(pointsBody.items) ? pointsBody.items : []
  const entryPoint = items.find((item) =>
    typeof item === 'object' && item !== null
    && 'key' in item && typeof item.key === 'string'
    && 'recordEntity' in item && item.recordEntity === entity) as { key: string } | undefined
  if (!entryPoint) throw new Error('No Entry Point starts this Entity.')

  const recordResponse = await fetch(
    `/api/records/${encodeURIComponent(entity)}/${encodeURIComponent(id)}`,
    { credentials: 'same-origin' })
  if (!recordResponse.ok) throw new Error('Could not read the record.')
  const record: unknown = await recordResponse.json()
  const data = typeof record === 'object' && record !== null && 'data' in record
    && typeof record.data === 'object' && record.data !== null ? record.data : {}

  const token = await csrfToken()
  const response = await fetch(`/api/runtime/entry-points/${encodeURIComponent(entryPoint.key)}/start`, {
    method: 'POST',
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
    body: JSON.stringify({ startId: crypto.randomUUID(), data }),
  })
  if (!response.ok) throw new Error('Could not start the workflow.')
  const started: unknown = await response.json()
  if (typeof started === 'object' && started !== null && 'recordId' in started
    && typeof started.recordId === 'string')
    openRecord(entity, started.recordId)
}

const grid: PageComponentRenderer = (props, { locale, refreshKey }) => {
  const entity = typeof props.entity === 'string' ? props.entity : ''
  const columns = toGridColumns(props.columns, locale)
  const sort = Array.isArray(props.sort) ? props.sort.filter(isGridSort) : []
  const filters = props.filters === undefined ? []
    : Array.isArray(props.filters) ? props.filters.map(toGridFilter) : [refusedFilter]
  const pageSize = typeof props.pageSize === 'number' && Number.isInteger(props.pageSize)
    ? props.pageSize : undefined
  if (entity.length === 0) return <div role="note">grid</div>
  return (
    <Grid
      entity={entity}
      columns={columns}
      sort={sort}
      filters={filters}
      pageSize={pageSize}
      refreshKey={refreshKey}
      onOpenRecord={(id) => openRecord(entity, id)}
      onStartWorkflow={(id) => startWorkflow(entity, id)}
    />
  )
}

// #542: submitting starts the Form's Workflow, or saves the record when it has none.
const form: PageComponentRenderer = ({ form }, { theme, onSubmitted }) => typeof form === 'string' && form.length > 0
  ? <Suspense fallback={null}><PageForm formKey={form} theme={theme} onOpenRecord={openRecord} onSubmitted={onSubmitted} /></Suspense>
  : <div role="note">form</div>

const taskInbox: PageComponentRenderer = (_, { applicationId, refreshKey }) => (
  <TaskInbox
    applicationId={applicationId}
    refreshKey={refreshKey}
    onOpenTask={(id) => navigate(`/tasks/${encodeURIComponent(id)}${applicationId ? `?applicationId=${encodeURIComponent(applicationId)}` : ''}`)}
    onOpenRecord={openRecord}
  />
)

const kpi: PageComponentRenderer = (props, { id, pageKey, locale, refreshKey }) => (
  <KpiCard
    refreshKey={refreshKey}
    pageKey={pageKey}
    component={{ id, ...props, label: readerText(props.label, locale) } as unknown as Parameters<typeof KpiCard>[0]['component']}
  />
)

const chart: PageComponentRenderer = (props, { id, pageKey, locale, refreshKey }) => (
  <ChartCard
    refreshKey={refreshKey}
    pageKey={pageKey}
    component={{ id, ...props, label: readerText(props.label, locale) } as unknown as Parameters<typeof ChartCard>[0]['component']}
  />
)

const defaultRenderers: Record<string, PageComponentRenderer> = {
  text,
  action,
  grid,
  form,
  kpi,
  chart,
  taskInbox,
  reportViewer,
}

export default defaultRenderers
