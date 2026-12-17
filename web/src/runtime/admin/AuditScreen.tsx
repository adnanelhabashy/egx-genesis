// #240: the Admin audit search and chain verification. The server filters, pages and
// authorises; this screen only renders what /api/admin/audit and /api/admin/audit/verify answer.
// #416: readable events, resolved actor names and a friendly detail dialog per row.
import { useCallback, useEffect, useRef, useState } from 'react'
import { CheckIcon, CopyIcon, FileSearchIcon, ShieldCheckIcon } from 'lucide-react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { Locale, StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent } from '../../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '../../ui/components/dialog'
import { Input } from '../../ui/components/input'
import { EmptyState, PageHeader } from '../../ui/components/page-header'
import { Skeleton } from '../../ui/components/skeleton'
import { StatusBadge } from '../../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'
import {
  actorLabel,
  auditSummary,
  detailLabel,
  eventLabel,
  isIsoDateTime,
  isUuid,
  shortId,
  utcLabel,
  type AuditRow,
} from './auditFormat'

type AuditPage = { items: AuditRow[]; nextBeforeSeq: number | null }
type ChainBreak = { seq: number; reason: string }
type Translate = (key: StringKey) => string

function CopyButton({ value, label, t }: { value: string; label: string; t: Translate }) {
  const [copied, setCopied] = useState(false)
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(true)
    } catch {
      // Selection and manual copy still work when the clipboard is unavailable.
    }
  }
  return (
    <Button
      type="button"
      variant="ghost"
      size="icon-xs"
      aria-label={t('admin.auditCopy').replace('{label}', label)}
      title={copied ? t('admin.auditCopied') : undefined}
      onClick={() => void copy()}
    >
      {copied
        ? <CheckIcon className="size-3 text-primary" aria-hidden="true" />
        : <CopyIcon className="size-3" aria-hidden="true" />}
    </Button>
  )
}

function ShortId({ value, label, t }: { value: string; label: string; t: Translate }) {
  return (
    <span className="inline-flex items-center gap-1.5">
      <span className="font-mono text-xs" title={value}>{shortId(value)}</span>
      <CopyButton value={value} label={label} t={t} />
    </span>
  )
}

function DetailValue({
  value,
  label,
  locale,
  t,
}: {
  value: unknown
  label: string
  locale: Locale
  t: Translate
}) {
  if (value === null || value === undefined || value === '') {
    return <span className="text-muted-foreground">—</span>
  }
  if (Array.isArray(value)) {
    return (
      <ul className="list-disc space-y-1 ps-4">
        {value.map((item, index) => (
          <li key={index}>
            <DetailValue value={item} label={label} locale={locale} t={t} />
          </li>
        ))}
      </ul>
    )
  }
  if (typeof value === 'object') {
    return (
      <dl className="space-y-1">
        {Object.entries(value).map(([key, nested]) => {
          const nestedLabel = detailLabel(key, locale)
          return (
            <div key={key} className="flex flex-wrap gap-x-2">
              <dt className="text-muted-foreground">{nestedLabel}:</dt>
              <dd><DetailValue value={nested} label={nestedLabel} locale={locale} t={t} /></dd>
            </div>
          )
        })}
      </dl>
    )
  }
  if (typeof value === 'boolean') {
    return <span>{value ? t('admin.auditYes') : t('admin.auditNo')}</span>
  }
  const text = String(value)
  const lowered = text.toLowerCase()
  if (lowered === 'true' || lowered === 'false') {
    return <span>{lowered === 'true' ? t('admin.auditYes') : t('admin.auditNo')}</span>
  }
  if (isIsoDateTime(text)) {
    return <time dateTime={text} className="egx-tabular">{formatDate(locale, text)}</time>
  }
  if (isUuid(text)) return <ShortId value={text} label={label} t={t} />
  return <span className="break-words whitespace-pre-wrap">{text}</span>
}

function AuditDetailDialog({
  row,
  locale,
  t,
  onClose,
  onCloseAutoFocus,
}: {
  row: AuditRow
  locale: Locale
  t: Translate
  onClose: () => void
  onCloseAutoFocus: (event: Event) => void
}) {
  const details = row.details ?? {}
  const appKey = typeof details.application === 'string' ? details.application
    : typeof details.applicationId === 'string' ? details.applicationId
      : typeof details.application_slug === 'string' ? details.application_slug
        : null
  const entries = Object.entries(details)
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent
        className="max-h-[85vh] overflow-y-auto sm:max-w-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
      >
        <DialogHeader>
          <DialogTitle className="flex flex-wrap items-center gap-2">
            <StatusBadge tone="info">{eventLabel(row.eventType)}</StatusBadge>
            <span className="text-xs font-normal text-muted-foreground">
              {t('admin.auditDetailFor').replace('{seq}', String(row.seq))}
            </span>
          </DialogTitle>
          <DialogDescription>
            <span className="font-mono text-xs">{row.eventType}</span>
          </DialogDescription>
        </DialogHeader>

        <dl className="grid gap-5 sm:grid-cols-2">
          <div className="space-y-1.5">
            <dt className="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              {t('admin.auditWhen')}
            </dt>
            <dd className="space-y-1 text-sm">
              <div>
                <div className="text-xs text-muted-foreground">{t('admin.auditLocalTime')}</div>
                <time dateTime={row.occurredAt}>{formatDate(locale, row.occurredAt)}</time>
              </div>
              <div>
                <div className="text-xs text-muted-foreground">{t('admin.auditUtc')}</div>
                <time dateTime={row.occurredAt} className="font-mono text-xs">
                  {utcLabel(row.occurredAt)}
                </time>
              </div>
            </dd>
          </div>

          <div className="space-y-1.5">
            <dt className="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              {t('admin.auditEvent')}
            </dt>
            <dd className="space-y-1 text-sm">
              <div className="font-medium">{eventLabel(row.eventType)}</div>
              <div className="font-mono text-xs text-muted-foreground">{row.eventType}</div>
            </dd>
          </div>

          <div className="space-y-1.5">
            <dt className="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              {t('admin.auditActor')}
            </dt>
            <dd className="space-y-1 text-sm">
              <div className="font-medium">{actorLabel(row, locale)}</div>
              <div className="text-muted-foreground">
                {isUuid(row.actor)
                  ? <ShortId value={row.actor} label={t('admin.auditActorId')} t={t} />
                  : <span className="font-mono text-xs">{row.actor}</span>}
              </div>
            </dd>
          </div>

          <div className="space-y-1.5">
            <dt className="text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              {t('admin.auditApplicationName')}
            </dt>
            <dd className="space-y-1 text-sm">
              <div className="font-medium">{row.applicationName ?? appKey ?? '—'}</div>
              {row.applicationName && appKey && (
                <div className="text-muted-foreground">
                  {isUuid(appKey)
                    ? <ShortId value={appKey} label={t('admin.auditApplicationName')} t={t} />
                    : <span className="font-mono text-xs">{appKey}</span>}
                </div>
              )}
            </dd>
          </div>
        </dl>

        <div className="space-y-3 border-t border-border pt-4">
          <h3 className="text-sm font-semibold text-foreground">{t('admin.auditDetails')}</h3>
          {entries.length === 0
            ? <p className="text-sm text-muted-foreground">{t('admin.auditDetailsEmpty')}</p>
            : (
                <dl className="divide-y divide-border rounded-lg border border-border bg-muted/30">
                  {entries.map(([key, value]) => {
                    const label = detailLabel(key, locale)
                    return (
                      <div key={key} className="grid gap-1 px-3 py-2.5 sm:grid-cols-[10rem_1fr] sm:gap-3">
                        <dt className="text-xs font-semibold text-muted-foreground">{label}</dt>
                        <dd className="text-sm text-foreground">
                          <DetailValue value={value} label={label} locale={locale} t={t} />
                        </dd>
                      </div>
                    )
                  })}
                </dl>
              )}
        </div>
      </DialogContent>
    </Dialog>
  )
}

export default function AuditScreen() {
  const { t, locale } = useLocale()
  const [page, setPage] = useState<AuditPage | null>(null)
  const [breaks, setBreaks] = useState<ChainBreak[] | null>(null)
  const [error, setError] = useState('')
  const [verifyError, setVerifyError] = useState('')
  const [loading, setLoading] = useState(true)
  // The query the current page came from: paging must not pick up unsubmitted form edits.
  const [applied, setApplied] = useState('take=50')
  const [forbidden, setForbidden] = useState(false)
  const [application, setApplication] = useState('')
  const [actor, setActor] = useState('')
  const [eventType, setEventType] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [selected, setSelected] = useState<AuditRow | null>(null)
  const rowRefs = useRef<Map<number, HTMLTableRowElement>>(new Map())
  const triggerRef = useRef<HTMLElement | null>(null)

  const load = useCallback(async (query: string) => {
    setLoading(true)
    try {
      const response = await fetch(`/api/admin/audit?${query}`, { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) { setError(`${t('admin.auditFailed')} (${response.status})`); return }
      setError('')
      setPage(await response.json() as AuditPage)
    } catch {
      setError(t('admin.auditFailed'))
    } finally {
      setLoading(false)
    }
  }, [t])

  useEffect(() => { void load('take=50') }, [load])

  const search = (event: { preventDefault: () => void }) => {
    event.preventDefault()
    const query = new URLSearchParams({ take: '50' })
    if (application.trim()) query.set('application', application.trim())
    if (actor.trim()) query.set('actor', actor.trim())
    if (eventType.trim()) query.set('event', eventType.trim())
    // A picked local time is sent as the instant it names; the server filters in UTC.
    if (from) query.set('from', new Date(from).toISOString())
    if (to) query.set('to', new Date(to).toISOString())
    setApplied(query.toString())
    void load(query.toString())
  }

  // One page older, with the filters the current page was read with.
  const older = () => {
    if (!page?.nextBeforeSeq) return
    const query = new URLSearchParams(applied)
    query.set('before_seq', String(page.nextBeforeSeq))
    void load(query.toString())
  }

  const verify = async () => {
    setVerifyError('')
    try {
      const response = await fetch('/api/admin/audit/verify', { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) { setVerifyError(`${t('admin.auditVerifyFailed')} (${response.status})`); return }
      setBreaks(((await response.json()) as { breaks: ChainBreak[] }).breaks)
    } catch {
      setVerifyError(t('admin.auditVerifyFailed'))
    }
  }

  const openRow = (row: AuditRow, trigger?: HTMLElement | null) => {
    triggerRef.current = trigger ?? rowRefs.current.get(row.seq) ?? null
    setSelected(row)
  }

  // The server refused: no filter form, no results, no verification.
  if (forbidden) return <Alert variant="destructive"><AlertDescription>{t('admin.auditForbidden')}</AlertDescription></Alert>

  return (
    <section aria-labelledby="admin-audit-title" className="space-y-6">
      <PageHeader
        headingId="admin-audit-title"
        eyebrow={t('admin.title')}
        title={t('admin.audit')}
        actions={(
          <Button type="button" variant="outline" onClick={() => void verify()}>
            <ShieldCheckIcon className="size-4 text-primary" aria-hidden="true" />
            <span>{t('admin.auditVerify')}</span>
          </Button>
        )}
      />

      {error && <Alert variant="destructive"><AlertDescription>{error}</AlertDescription></Alert>}
      {verifyError && <Alert variant="destructive"><AlertDescription>{verifyError}</AlertDescription></Alert>}
      {breaks?.length === 0 && <Alert variant="success"><AlertDescription role="status">{t('admin.auditIntact')}</AlertDescription></Alert>}
      {breaks && breaks.length > 0 && (
        <Alert variant="destructive">
          <AlertDescription>
            <ul className="list-disc space-y-1 ps-5">
              {breaks.map(chainBreak => (
                <li key={`${chainBreak.seq}:${chainBreak.reason}`}>
                  {t('admin.auditBroken').replace('{seq}', String(chainBreak.seq))
                    .replace('{reason}', chainBreak.reason)}
                </li>
              ))}
            </ul>
          </AlertDescription>
        </Alert>
      )}

      <Card>
        <CardContent className="pt-6">
          <form onSubmit={event => void search(event)} className="grid items-end gap-4 sm:grid-cols-2 lg:grid-cols-3">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.auditApplication')}</span>
              <Input value={application} onChange={event => setApplication(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.auditActor')}</span>
              <Input value={actor} onChange={event => setActor(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.auditEvent')}</span>
              <Input value={eventType} onChange={event => setEventType(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.auditFrom')}</span>
              <Input type="datetime-local" value={from} onChange={event => setFrom(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.auditTo')}</span>
              <Input type="datetime-local" value={to} onChange={event => setTo(event.target.value)} />
            </label>
            <Button type="submit">{t('admin.auditSearch')}</Button>
          </form>
        </CardContent>
      </Card>

      {loading && (
        <Card>
          <CardContent className="space-y-3 pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
            <Skeleton aria-hidden="true" className="h-10 w-full" />
          </CardContent>
        </Card>
      )}

      {!loading && page?.items.length === 0 && (
        <EmptyState
          icon={<FileSearchIcon className="size-6" aria-hidden="true" />}
          title={t('admin.auditEmpty')}
        />
      )}

      {page && page.items.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('admin.auditSeq')}</TableHead>
              <TableHead>{t('admin.auditWhen')}</TableHead>
              <TableHead>{t('admin.auditEvent')}</TableHead>
              <TableHead>{t('admin.auditActor')}</TableHead>
              <TableHead>{t('admin.auditDetails')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {page.items.map(row => (
              <TableRow
                key={row.seq}
                ref={(node) => {
                  if (node) rowRefs.current.set(row.seq, node)
                  else rowRefs.current.delete(row.seq)
                }}
                tabIndex={0}
                aria-haspopup="dialog"
                aria-expanded={selected?.seq === row.seq}
                onClick={event => openRow(row, event.currentTarget)}
                onKeyDown={(event) => {
                  if (event.key === 'Enter' || event.key === ' ') {
                    event.preventDefault()
                    openRow(row, event.currentTarget)
                  }
                }}
                className="cursor-pointer outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-inset"
              >
                <TableCell className="egx-tabular font-semibold">{row.seq}</TableCell>
                {/* Local time for the reader; the stored UTC value stays in dateTime. */}
                <TableCell className="egx-tabular text-xs text-muted-foreground">
                  <time dateTime={row.occurredAt}>{new Date(row.occurredAt).toLocaleString()}</time>
                </TableCell>
                <TableCell>
                  <span title={row.eventType}>
                    <StatusBadge tone="info">
                      <span className="max-w-[16rem] truncate">{eventLabel(row.eventType)}</span>
                      <span className="sr-only"> ({row.eventType})</span>
                    </StatusBadge>
                  </span>
                </TableCell>
                <TableCell>
                  <span className="block max-w-[14rem] truncate text-sm" title={row.actor}>
                    {actorLabel(row, locale)}
                  </span>
                </TableCell>
                <TableCell>
                  <span
                    className="block max-w-md truncate text-xs text-muted-foreground"
                    title={auditSummary(row, locale)}
                  >
                    {auditSummary(row, locale)}
                  </span>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}

      {page && page.nextBeforeSeq != null && (
        <div className="flex justify-end">
          <Button type="button" variant="outline" onClick={older}>{t('admin.auditOlder')}</Button>
        </div>
      )}

      {selected && (
        <AuditDetailDialog
          key={selected.seq}
          row={selected}
          locale={locale}
          t={t}
          onClose={() => setSelected(null)}
          onCloseAutoFocus={(event) => {
            event.preventDefault()
            triggerRef.current?.focus()
          }}
        />
      )}
    </section>
  )
}
