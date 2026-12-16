// #240: the Admin audit search and chain verification. The server filters, pages and
// authorises; this screen only renders what /api/admin/audit and /api/admin/audit/verify answer.
import { useCallback, useEffect, useState } from 'react'
import { FileSearchIcon, ShieldCheckIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent } from '../../ui/components/card'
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

type AuditRow = { seq: number; occurredAt: string; eventType: string; actor: string;
  details: Record<string, string | null> }
type AuditPage = { items: AuditRow[]; nextBeforeSeq: number | null }
type ChainBreak = { seq: number; reason: string }

export default function AuditScreen() {
  const { t } = useLocale()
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
              <TableRow key={row.seq}>
                <TableCell className="egx-tabular font-semibold">{row.seq}</TableCell>
                {/* Local time for the reader; the stored UTC value stays in dateTime. */}
                <TableCell className="egx-tabular text-xs text-muted-foreground">
                  <time dateTime={row.occurredAt}>{new Date(row.occurredAt).toLocaleString()}</time>
                </TableCell>
                <TableCell>
                  <StatusBadge tone="info">{row.eventType}</StatusBadge>
                </TableCell>
                <TableCell className="font-mono text-xs text-muted-foreground">{row.actor}</TableCell>
                <TableCell>
                  <code className="block max-w-md truncate rounded bg-muted px-2 py-1 text-xs text-foreground">
                    {JSON.stringify(row.details)}
                  </code>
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
    </section>
  )
}
