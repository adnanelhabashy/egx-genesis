// #102: CSV/XLSX export of the Grid's current query. The server enforces field permissions,
// Partner scope and the 10 000-row cap; this control only builds the query string and shows
// the two refusal messages the Grid can explain.
import { useState } from 'react'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'

export type GridExportQuery = {
  filters: { field: string; op: string; value: string }[]
  sort: { field: string; descending: boolean }[]
  take: number
  search?: string
}

export type GridExportButtonProps = {
  entity: string
  query: GridExportQuery
  onExported?: (format: 'csv' | 'xlsx') => void
}

export default function GridExportButton({ entity, query, onExported }: GridExportButtonProps) {
  const { t } = useLocale()
  const [error, setError] = useState<StringKey | null>(null)
  const [busy, setBusy] = useState(false)

  const download = async (format: 'csv' | 'xlsx') => {
    setError(null)
    setBusy(true)
    try {
      const params = new URLSearchParams()
      params.set('format', format)
      for (const spec of query.sort)
        params.append('sort', spec.descending ? `${spec.field}:desc` : spec.field)
      for (const filter of query.filters)
        params.append('filter', `${filter.field}:${filter.op}:${filter.value}`)
      if (query.search) params.set('q', query.search)
      const response = await fetch(
        `/api/records/${encodeURIComponent(entity)}/export?${params.toString()}`,
        { credentials: 'same-origin' },
      )
      if (!response.ok) {
        let code: unknown
        try {
          const body: unknown = await response.json()
          if (typeof body === 'object' && body !== null && 'error' in body) code = body.error
        } catch {
          // Non-JSON error bodies still show the generic export failure.
        }
        setError(code === 'export_too_large'
          ? 'grid.exportTooLarge'
          : code === 'unreadable_field'
            ? 'grid.exportUnreadable'
            : 'grid.exportFailed')
        return
      }
      const blob = await response.blob()
      if (typeof URL.createObjectURL === 'function') {
        const url = URL.createObjectURL(blob)
        const link = document.createElement('a')
        link.href = url
        link.download = `${entity}.${format}`
        document.body.appendChild(link)
        link.click()
        link.remove()
        URL.revokeObjectURL(url)
      }
      onExported?.(format)
    } catch {
      setError('grid.exportFailed')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="flex flex-wrap items-center gap-2">
      <Button
        type="button"
        size="sm"
        variant="outline"
        disabled={busy}
        onClick={() => void download('csv')}
      >
        {t('grid.exportCsv')}
      </Button>
      <Button
        type="button"
        size="sm"
        variant="outline"
        disabled={busy}
        onClick={() => void download('xlsx')}
      >
        {t('grid.exportXlsx')}
      </Button>
      {error && (
        <Alert variant="destructive">
          <AlertDescription>{t(error)}</AlertDescription>
        </Alert>
      )}
    </div>
  )
}
