// The Record page (#239): a Business Record's readable fields and its completed steps. The
// API strips unreadable fields and checks the record's read permission and Partner scope
// before it reads any event, so a 404 hides both the fields and the history.
import { useEffect, useState } from 'react'
import { HistoryIcon } from 'lucide-react'
import { formatDate } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { cn } from '../ui/lib/utils'
import SubmissionPanel from './SubmissionPanel'

export type RecordPageProps = {
  entity: string
  id: string
  lang: 'en' | 'ar'
}

export interface RecordData {
  id: string
  entity: string
  data: Record<string, unknown>
  revision: number
  dataModelVersion: number
}

export interface RecordHistoryEntry {
  at: string
  step: string
  actor: string | null
  /** The person's name; null when unknown, or when the reader may not see it (#530). */
  actorName?: string | null
  outcome: string | null
  comment: string | null
}

// A Localised Text value is one object holding both languages (ADR-0038).
function localised(value: unknown, lang: 'en' | 'ar'): string | null {
  if (typeof value !== 'object' || value === null) return null
  if (!('ar' in value) && !('en' in value)) return null
  const ar = 'ar' in value && typeof value.ar === 'string' ? value.ar : null
  const en = 'en' in value && typeof value.en === 'string' ? value.en : null
  return lang === 'ar' ? (ar ?? en) : (en ?? ar)
}

function display(value: unknown, lang: 'en' | 'ar'): string {
  const text = localised(value, lang)
  if (text !== null) return text
  if (value === null || value === undefined) return ''
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}

export default function RecordPage({ entity, id, lang }: RecordPageProps) {
  const { t } = useLocale()
  const [record, setRecord] = useState<RecordData | null>(null)
  const [entries, setEntries] = useState<RecordHistoryEntry[] | null>(null)
  const [message, setMessage] = useState<StringKey | null>('record.loading')

  useEffect(() => {
    let active = true
    void (async () => {
      const base = `/api/records/${encodeURIComponent(entity)}/${encodeURIComponent(id)}`
      try {
        const [recordResponse, historyResponse] = await Promise.all([
          fetch(base, { credentials: 'same-origin' }),
          fetch(`${base}/history`, { credentials: 'same-origin' }),
        ])
        if (!active) return
        if (recordResponse.status === 404 || historyResponse.status === 404) {
          setMessage('record.notAvailable')
          return
        }
        if (!recordResponse.ok || !historyResponse.ok) {
          setMessage('record.error')
          return
        }
        setRecord((await recordResponse.json()) as RecordData)
        // The endpoint's contract: { entries: [...] } (#239).
        const historyBody = (await historyResponse.json()) as { entries: RecordHistoryEntry[] }
        setEntries(historyBody.entries)
        setMessage(null)
      } catch {
        if (active) setMessage('record.error')
      }
    })()
    return () => { active = false }
  }, [entity, id])

  return (
    <section aria-labelledby="record-title" dir={lang === 'ar' ? 'rtl' : 'ltr'} className="space-y-6">
      <PageHeader
        headingId="record-title"
        eyebrow={entity}
        title={t('record.title')}
        actions={record ? (
          <div className="flex items-center gap-2">
            <Badge variant="outline" className="egx-tabular">r{record.revision}</Badge>
            <Badge variant="secondary" className="egx-tabular">v{record.dataModelVersion}</Badge>
          </div>
        ) : undefined}
      />

      {message && (
        <div role="status" aria-live="polite" className="space-y-4">
          <p className="text-sm text-muted-foreground">{t(message)}</p>
          {message === 'record.loading' && (
            <>
              <Skeleton className="h-32 w-full" />
              <Skeleton className="h-40 w-full" />
            </>
          )}
          {message === 'record.notAvailable' && (
            <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>
          )}
        </div>
      )}

      {record && entries && (
        <>
          <Card>
            <CardContent className="pt-6">
              <dl className="grid gap-x-8 gap-y-4 sm:grid-cols-2">
                {Object.entries(record.data).map(([field, value]) => (
                  <div key={field} className="space-y-1 border-b border-border pb-3 last:border-b-0 sm:[&:nth-last-child(2)]:border-b-0">
                    <dt className="text-xs font-semibold uppercase tracking-wider text-muted-foreground">{field}</dt>
                    <dd dir="auto" className="egx-tabular text-base font-medium text-foreground">{display(value, lang)}</dd>
                  </div>
                ))}
              </dl>
            </CardContent>
          </Card>

          <SubmissionPanel entity={entity} recordId={id} />

          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="flex items-center gap-2 text-base font-semibold">
                <HistoryIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('record.history.step')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="pt-5">
              {entries.length === 0 ? (
                <EmptyState
                  icon={<HistoryIcon className="size-6" aria-hidden="true" />}
                  title={t('record.emptyHistory')}
                />
              ) : (
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead>{t('record.history.step')}</TableHead>
                      <TableHead>{t('record.history.actor')}</TableHead>
                      <TableHead>{t('record.history.outcome')}</TableHead>
                      <TableHead>{t('record.history.comment')}</TableHead>
                      <TableHead>{t('record.history.at')}</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {entries.map((entry, index) => (
                      <TableRow key={`${entry.at}-${index}`}>
                        <TableCell className="font-semibold">{entry.step}</TableCell>
                        <TableCell dir="auto" className={cn('text-muted-foreground', !entry.actorName && 'font-mono text-xs')}>{entry.actorName ?? entry.actor ?? '—'}</TableCell>
                        <TableCell>
                          {entry.outcome ? <StatusBadge tone="info">{entry.outcome}</StatusBadge> : '—'}
                        </TableCell>
                        <TableCell dir="auto" className="max-w-xs whitespace-pre-wrap break-words text-sm">
                          {entry.comment ?? '—'}
                        </TableCell>
                        <TableCell className="egx-tabular text-xs text-muted-foreground">
                          <time dateTime={entry.at}>{formatDate(lang, entry.at)}</time>
                        </TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}
            </CardContent>
          </Card>
        </>
      )}
    </section>
  )
}
