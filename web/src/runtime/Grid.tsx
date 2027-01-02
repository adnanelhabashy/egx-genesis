// #101: a Grid Definition rendered with TanStack Table on the headless table and own RTL
// markup. Every page, sort, filter and row action goes through the Records query route;
// this component never builds SQL and keeps unreadable fields out because the server strips them.
import { useEffect, useRef, useState, type FormEvent } from 'react'
import { createColumnHelper, tableFeatures, useTable } from '@tanstack/react-table'
import { FileTextIcon, SearchIcon } from 'lucide-react'
import { formatDate, formatNumber } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as direction, type Locale, type StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Input } from '../ui/components/input'
import { EmptyState } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import GridExportButton from './GridExportButton'

export type GridColumn = { field: string; header: string; type?: string }
export type GridRow = { id: string; dataModelVersion: number; data: Record<string, unknown> }
export type GridSortSpec = { field: string; descending?: boolean }
export type GridFilterSpec = { field: string; op: string; value: string }

const aggregateFunctions = ['count', 'sum', 'avg', 'min', 'max'] as const
type AggregateFunction = (typeof aggregateFunctions)[number]

const functionLabelKeys: Record<AggregateFunction, StringKey> = {
  count: 'grid.fn.count',
  sum: 'grid.fn.sum',
  avg: 'grid.fn.avg',
  min: 'grid.fn.min',
  max: 'grid.fn.max',
}

function isAggregateFunction(value: string): value is AggregateFunction {
  return aggregateFunctions.some((candidate) => candidate === value)
}

// The Grid Definition carries no Data Model type today; a column whose type is known
// counts when it is number/integer, otherwise the loaded rows decide (number fields are
// JSON numbers, strings/dates/booleans/localised text are not).
function isNumericColumn(column: GridColumn, rows: GridRow[]): boolean {
  if (column.type === 'number' || column.type === 'integer') return true
  if (column.type !== undefined) return false
  let sawNumber = false
  for (const row of rows) {
    const value = row.data[column.field]
    if (value === null || value === undefined) continue
    if (typeof value !== 'number') return false
    sawNumber = true
  }
  return sawNumber
}

export type GridProps = {
  entity: string
  columns: GridColumn[]
  sort?: GridSortSpec[]
  filters?: GridFilterSpec[]
  pageSize?: number
  /** A change loads the rows again and keeps the page, sort and search (#530). */
  refreshKey?: number
  onOpenRecord: (id: string) => void
  onStartWorkflow: (id: string) => void
}

type Status = 'loading' | 'ready' | 'empty' | 'error'
type AggregateGroup = { group: string | null; value: number }

function isAggregateGroup(value: unknown): value is AggregateGroup {
  if (typeof value !== 'object' || value === null) return false
  const entry = value as Partial<AggregateGroup>
  return (entry.group === null || typeof entry.group === 'string')
    && typeof entry.value === 'number'
}

function parseAggregateGroups(body: unknown): AggregateGroup[] {
  if (typeof body !== 'object' || body === null || !('groups' in body)) return []
  return Array.isArray(body.groups) ? body.groups.filter(isAggregateGroup) : []
}

const features = tableFeatures({})
const columnHelper = createColumnHelper<typeof features, GridRow>()

const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/
const DATE_TIME = /^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}/
const DECIMAL = /^-?\d+(?:\.\d+)?$/

const dateOnlyFormats: Record<Locale, Intl.DateTimeFormat> = {
  ar: new Intl.DateTimeFormat('ar-EG-u-nu-latn-ca-gregory', { dateStyle: 'medium', timeZone: 'UTC' }),
  en: new Intl.DateTimeFormat('en-GB', { dateStyle: 'medium', timeZone: 'UTC' }),
}

function localised(value: unknown, locale: Locale): string | null {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return null
  if (!('ar' in value) && !('en' in value)) return null
  const ar = 'ar' in value && typeof value.ar === 'string' && value.ar.length > 0 ? value.ar : null
  const en = 'en' in value && typeof value.en === 'string' && value.en.length > 0 ? value.en : null
  if (ar === null && en === null) return null
  return locale === 'ar' ? (ar ?? en) : (en ?? ar)
}

function formatDecimal(locale: Locale, value: string): string {
  const dot = value.indexOf('.')
  const fraction = dot >= 0 ? value.length - dot - 1 : 0
  const formatter = new Intl.NumberFormat(locale === 'ar' ? 'ar-EG-u-nu-latn' : 'en-GB', {
    minimumFractionDigits: fraction,
    maximumFractionDigits: fraction,
  })
  return formatter.format(Number(value))
}

/** Cell display formatting (#101 decisions): localisedText follows the page language,
 * date/datetime and decimal strings are formatted for the locale, never as raw ISO or JSON. */
export function formatCellValue(
  value: unknown,
  locale: Locale,
  t: (key: StringKey) => string,
): string {
  if (value === null || value === undefined || value === '') return '—'
  const localisedValue = localised(value, locale)
  if (localisedValue !== null) return localisedValue
  if (typeof value === 'boolean') return value ? t('grid.yes') : t('grid.no')
  if (typeof value === 'number') return formatNumber(locale, value)
  if (typeof value === 'string') {
    if (DATE_ONLY.test(value) && !Number.isNaN(Date.parse(`${value}T00:00:00Z`)))
      return dateOnlyFormats[locale].format(new Date(`${value}T00:00:00Z`))
    if (DATE_TIME.test(value) && !Number.isNaN(Date.parse(value)))
      return formatDate(locale, value)
    if (DECIMAL.test(value)) return formatDecimal(locale, value)
    return value
  }
  return JSON.stringify(value)
}

function isGridRow(value: unknown): value is GridRow {
  if (typeof value !== 'object' || value === null) return false
  const row = value as Partial<GridRow>
  return typeof row.id === 'string'
    && typeof row.dataModelVersion === 'number'
    && typeof row.data === 'object' && row.data !== null && !Array.isArray(row.data)
}

function buildUrl(
  entity: string,
  pageSize: number,
  skip: number,
  sort: GridSortSpec[],
  filters: GridFilterSpec[],
  search: string,
): string {
  const params = new URLSearchParams()
  params.set('take', String(pageSize))
  if (skip > 0) params.set('skip', String(skip))
  for (const spec of sort)
    params.append('sort', spec.descending ? `${spec.field}:desc` : spec.field)
  for (const filter of filters)
    params.append('filter', `${filter.field}:${filter.op}:${filter.value}`)
  if (search) params.set('q', search)
  return `/api/records/${encodeURIComponent(entity)}?${params.toString()}`
}

export function Grid({
  entity,
  columns,
  sort = [],
  filters = [],
  pageSize = 50,
  refreshKey = 0,
  onOpenRecord,
  onStartWorkflow,
}: GridProps) {
  const { t, locale } = useLocale()
  const [rows, setRows] = useState<GridRow[]>([])
  const [total, setTotal] = useState(0)
  const [skip, setSkip] = useState(0)
  const [sortState, setSortState] = useState<GridSortSpec[]>(sort)
  // #538: the typed text applies on Enter or the button, so one search is one query.
  const [searchText, setSearchText] = useState('')
  const [search, setSearch] = useState('')
  const [status, setStatus] = useState<Status>('loading')
  const [actionError, setActionError] = useState(false)
  const [groupBy, setGroupBy] = useState('')
  const [aggregateFunction, setAggregateFunction] = useState<AggregateFunction>('count')
  const [valueField, setValueField] = useState('')
  const [groups, setGroups] = useState<AggregateGroup[]>([])

  const numericColumns = columns.filter((column) => isNumericColumn(column, rows))
  const effectiveValueField = aggregateFunction === 'count'
    ? ''
    : numericColumns.some((column) => column.field === valueField)
      ? valueField
      : numericColumns[0]?.field ?? ''

  const shownRefresh = useRef(refreshKey)
  const filterKey = JSON.stringify(filters)
  useEffect(() => {
    let active = true
    const controller = new AbortController()
    const parsedFilters = JSON.parse(filterKey) as GridFilterSpec[]
    // A refresh keeps the rows on screen until the new ones are there.
    if (shownRefresh.current === refreshKey) setStatus('loading')
    shownRefresh.current = refreshKey
    void (async () => {
      try {
        const response = await fetch(buildUrl(entity, pageSize, skip, sortState, parsedFilters, search), {
          credentials: 'same-origin',
          signal: controller.signal,
        })
        if (!active) return
        if (!response.ok) {
          setStatus('error')
          return
        }
        const body: unknown = await response.json()
        if (!active) return
        if (!Array.isArray(body)) {
          setStatus('error')
          return
        }
        const nextRows = body.filter(isGridRow)
        const header = response.headers.get('X-Total-Count')
        const nextTotal = header !== null && /^\d+$/.test(header) ? Number(header) : nextRows.length
        setRows(nextRows)
        setTotal(nextTotal)
        setStatus(nextRows.length === 0 ? 'empty' : 'ready')
      } catch {
        if (active && !controller.signal.aborted) setStatus('error')
      }
    })()
    return () => {
      active = false
      controller.abort()
    }
  }, [entity, pageSize, skip, sortState, filterKey, search, refreshKey])

  useEffect(() => {
    setSkip(0)
  }, [entity])

  useEffect(() => {
    if (!groupBy) {
      setGroups([])
      return
    }
    let active = true
    const controller = new AbortController()
    const parsedFilters = JSON.parse(filterKey) as GridFilterSpec[]
    const params = new URLSearchParams()
    params.set('groupBy', groupBy)
    params.set('function', aggregateFunction)
    if (aggregateFunction !== 'count' && effectiveValueField)
      params.set('valueField', effectiveValueField)
    for (const filter of parsedFilters)
      params.append('filter', `${filter.field}:${filter.op}:${filter.value}`)
    if (search) params.set('q', search)
    void (async () => {
      try {
        const response = await fetch(
          `/api/records/${encodeURIComponent(entity)}/aggregate?${params.toString()}`,
          { credentials: 'same-origin', signal: controller.signal },
        )
        if (!active) return
        if (!response.ok) {
          setGroups([])
          return
        }
        const body: unknown = await response.json()
        if (!active) return
        setGroups(parseAggregateGroups(body))
      } catch {
        if (active && !controller.signal.aborted) setGroups([])
      }
    })()
    return () => {
      active = false
      controller.abort()
    }
  }, [entity, groupBy, aggregateFunction, effectiveValueField, filterKey, search, refreshKey])

  const activeSort = (field: string) => sortState.find((spec) => spec.field === field)
  const toggleSort = (field: string) => {
    setSkip(0)
    setSortState((current) => {
      const active = current.find((spec) => spec.field === field)
      if (!active) return [{ field, descending: false }]
      return [{ field, descending: !active.descending }]
    })
  }

  const applySearch = (text: string) => {
    setSkip(0)
    setSearch(text.trim())
  }

  const startWorkflow = (id: string) => {
    setActionError(false)
    try {
      const result = onStartWorkflow(id) as unknown
      if (result instanceof Promise) void result.catch(() => setActionError(true))
    } catch {
      setActionError(true)
    }
  }

  const tableColumns = [
    ...columns.map((column) =>
      columnHelper.accessor((row) => row.data[column.field], {
        id: column.field,
        header: () => {
          const sortSpec = activeSort(column.field)
          return (
            <button
              type="button"
              aria-label={column.header}
              onClick={() => toggleSort(column.field)}
              className="inline-flex min-h-8 items-center gap-1 rounded-sm text-start font-semibold text-foreground outline-none hover:text-primary focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
            >
              <span>{column.header}</span>
              <span aria-hidden="true">{sortSpec ? (sortSpec.descending ? '▼' : '▲') : ''}</span>
            </button>
          )
        },
        cell: (info) => formatCellValue(info.getValue(), locale, t),
      }),
    ),
    columnHelper.display({
      id: 'actions',
      header: () => t('grid.actions'),
      cell: ({ row }) => (
        <div className="flex items-center gap-2">
          <Button type="button" size="xs" variant="outline" onClick={() => onOpenRecord(row.original.id)}>
            {t('grid.open')}
          </Button>
          <Button type="button" size="xs" variant="secondary" onClick={() => startWorkflow(row.original.id)}>
            {t('grid.startWorkflow')}
          </Button>
        </div>
      ),
    }),
  ]
  const table = useTable({ features, columns: tableColumns, data: rows })
  const page = Math.floor(skip / pageSize) + 1
  const pages = Math.max(1, Math.ceil(total / pageSize))
  const from = total === 0 ? 0 : skip + 1
  const to = Math.min(skip + rows.length, total)

  return (
    <section aria-label={entity} dir={direction(locale)} className="space-y-4">
      <div className="flex flex-wrap items-center gap-3">
        <form
          role="search"
          className="flex items-center gap-2"
          onSubmit={(event: FormEvent) => {
            event.preventDefault()
            applySearch(searchText)
          }}
        >
          <Input
            type="search"
            dir="auto"
            maxLength={200}
            className="h-8 w-56"
            aria-label={t('grid.search')}
            placeholder={t('grid.search')}
            value={searchText}
            onChange={(event) => {
              setSearchText(event.target.value)
              // Emptying the box, also with the browser's clear button, shows every row again.
              if (event.target.value === '') applySearch('')
            }}
          />
          <Button type="submit" size="sm" variant="outline">
            <SearchIcon className="size-3.5" aria-hidden="true" />
            <span>{t('grid.searchButton')}</span>
          </Button>
        </form>
        <label className="flex items-center gap-2 text-sm">
          <span>{t('grid.groupBy')}</span>
          <select
            aria-label={t('grid.groupBy')}
            className="min-h-8 rounded-sm border border-input bg-background px-2 text-sm"
            value={groupBy}
            onChange={(event) => setGroupBy(event.target.value)}
          >
            <option value="">{t('grid.noGroup')}</option>
            {columns.map((column) => (
              <option key={column.field} value={column.field}>{column.header}</option>
            ))}
          </select>
        </label>
        <label className="flex items-center gap-2 text-sm">
          <span>{t('grid.function')}</span>
          <select
            aria-label={t('grid.function')}
            className="min-h-8 rounded-sm border border-input bg-background px-2 text-sm"
            value={aggregateFunction}
            onChange={(event) => {
              if (isAggregateFunction(event.target.value)) setAggregateFunction(event.target.value)
            }}
          >
            {aggregateFunctions.map((name) => (
              <option key={name} value={name}>{t(functionLabelKeys[name])}</option>
            ))}
          </select>
        </label>
        {aggregateFunction !== 'count' && numericColumns.length > 0 && (
          <label className="flex items-center gap-2 text-sm">
            <span>{t('grid.valueField')}</span>
            <select
              aria-label={t('grid.valueField')}
              className="min-h-8 rounded-sm border border-input bg-background px-2 text-sm"
              value={effectiveValueField}
              onChange={(event) => setValueField(event.target.value)}
            >
              {numericColumns.map((column) => (
                <option key={column.field} value={column.field}>{column.header}</option>
              ))}
            </select>
          </label>
        )}
        <GridExportButton
          entity={entity}
          query={{
            filters,
            sort: sortState.map((spec) => ({ field: spec.field, descending: spec.descending ?? false })),
            take: pageSize,
            search,
          }}
        />
      </div>
      {groupBy && groups.length > 0 && (
        <div
          aria-label={t('grid.aggregate')}
          className="flex flex-wrap items-center gap-3 rounded-md border px-3 py-2 text-sm"
        >
          {groups.map((entry) => (
            <span key={entry.group ?? ''}>
              {entry.group ?? '—'}: {formatNumber(locale, entry.value)}
            </span>
          ))}
        </div>
      )}
      {status === 'loading' && (
        <div role="status" aria-live="polite" className="space-y-3">
          <p className="text-sm text-muted-foreground">{t('grid.loading')}</p>
          <Skeleton className="h-40 w-full" />
        </div>
      )}
      {status === 'error' && (
        <Alert variant="destructive">
          <AlertDescription>{t('grid.error')}</AlertDescription>
        </Alert>
      )}
      {status === 'empty' && (
        <EmptyState
          icon={<FileTextIcon className="size-6" aria-hidden="true" />}
          title={t(search ? 'grid.noMatches' : 'grid.empty')}
        />
      )}
      {status === 'ready' && (
        <>
          {actionError && (
            <Alert variant="destructive">
              <AlertDescription>{t('grid.startFailed')}</AlertDescription>
            </Alert>
          )}
          <Table>
            <TableHeader>
              {table.getHeaderGroups().map((group) => (
                <TableRow key={group.id}>
                  {group.headers.map((header) => {
                    const field = header.column.id
                    const sortSpec = activeSort(field)
                    return (
                      <TableHead
                        key={header.id}
                        scope="col"
                        aria-sort={field === 'actions'
                          ? undefined
                          : sortSpec
                            ? (sortSpec.descending ? 'descending' : 'ascending')
                            : 'none'}
                      >
                        {header.isPlaceholder ? null : <table.FlexRender header={header} />}
                      </TableHead>
                    )
                  })}
                </TableRow>
              ))}
            </TableHeader>
            <TableBody>
              {table.getRowModel().rows.map((row) => (
                <TableRow key={row.id}>
                  {row.getAllCells().map((cell) => (
                    <TableCell key={cell.id} dir={cell.column.id === 'actions' ? undefined : 'auto'}>
                      <table.FlexRender cell={cell} />
                    </TableCell>
                  ))}
                </TableRow>
              ))}
            </TableBody>
          </Table>
          <div className="flex flex-wrap items-center justify-between gap-3">
            <p role="status" className="text-sm text-muted-foreground">
              {t('grid.range').replace('{from}', String(from)).replace('{to}', String(to)).replace('{total}', String(total))}
            </p>
            <div className="flex items-center gap-2">
              <Button
                type="button"
                size="sm"
                variant="outline"
                disabled={skip === 0}
                onClick={() => setSkip(Math.max(0, skip - pageSize))}
              >
                {t('grid.previous')}
              </Button>
              <span className="text-sm text-muted-foreground">
                {t('grid.page').replace('{page}', String(page)).replace('{pages}', String(pages))}
              </span>
              <Button
                type="button"
                size="sm"
                variant="outline"
                disabled={skip + pageSize >= total}
                onClick={() => setSkip(skip + pageSize)}
              >
                {t('grid.next')}
              </Button>
            </div>
          </div>
        </>
      )}
    </section>
  )
}

export default Grid
