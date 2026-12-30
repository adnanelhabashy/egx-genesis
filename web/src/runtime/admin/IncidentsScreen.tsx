// #95 / ADR-0040: the Incident view for the Admin and an Application Role holding
// incident:handle. The server authorises, pages and audits; the screen shows only outcome
// and errorCode from detail (never input, output, record values or credentials).
import { useCallback, useEffect, useState } from 'react'
import { AlertTriangleIcon, ShieldAlertIcon } from 'lucide-react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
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
import { Textarea } from '../../ui/components/textarea'
import { adminWrite } from './adminApi'

export type IncidentRow = {
  id: string; kind: string; state: string; attempt: number;
  workflowInstanceId: string | null; dataOperationKey: string | null;
  openedAt: string; detail: { errorCode?: string; outcome?: string };
}

export type IncidentsScreenProps = {
  applicationSlug: string;
  canHandle: boolean;
  incidents: IncidentRow[];
  nextAfter: string | null;
  onAction: (incidentId: string, action: 'retry' | 'cancel' | 'resolve', reason: string) => Promise<void>;
}

type Action = 'retry' | 'cancel' | 'resolve'

export function IncidentsScreen({
  applicationSlug,
  canHandle,
  incidents,
  onAction,
}: IncidentsScreenProps) {
  const { t, locale } = useLocale()
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<StringKey | null>(null)

  if (!canHandle) {
    return (
      <Alert variant="destructive">
        <AlertDescription>{t('admin.incidentsNoPermission')}</AlertDescription>
      </Alert>
    )
  }

  const ordered = [...incidents].sort((left, right) =>
    left.openedAt.localeCompare(right.openedAt) || left.id.localeCompare(right.id))
  const trimmed = reason.trim()

  const act = async (incidentId: string, action: Action) => {
    if (!trimmed) return
    setBusy(`${incidentId}:${action}`)
    setError(null)
    try {
      await onAction(incidentId, action, trimmed)
      setReason('')
    } catch {
      setError('admin.incidentActionFailed')
    } finally {
      setBusy(null)
    }
  }

  return (
    <section aria-labelledby="incidents-title" className="space-y-6">
      <PageHeader
        headingId="incidents-title"
        eyebrow={applicationSlug}
        title={t('admin.incidents')}
      />
      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      {ordered.length === 0 ? (
        <EmptyState
          icon={<ShieldAlertIcon className="size-6" aria-hidden="true" />}
          title={t('admin.noIncidents')}
        />
      ) : (
        <Card>
          <CardHeader className="border-b border-border pb-4">
            <CardTitle className="flex items-center gap-2">
              <AlertTriangleIcon className="size-4 text-destructive" aria-hidden="true" />
              <h3 className="text-base font-semibold">{t('admin.incidentsList')}</h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-4 pt-5">
            <label className="block space-y-1.5 text-sm font-medium">
              <span>{t('admin.reason')}</span>
              <Textarea value={reason} onChange={event => setReason(event.target.value)} required />
            </label>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('admin.incidentKind')} / {t('admin.state')}</TableHead>
                  <TableHead>{t('admin.incidentAttempt')}</TableHead>
                  <TableHead>{t('admin.incidentOperation')}</TableHead>
                  <TableHead>{t('admin.incidentDetail')}</TableHead>
                  <TableHead>{t('admin.incidentOpenedAt')}</TableHead>
                  <TableHead>{t('admin.actions')}</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {ordered.map(row => (
                  <TableRow key={row.id}>
                    <TableCell>
                      <span className="mb-1 block font-medium">{row.kind}</span>
                      <StatusBadge tone={row.state === 'open' ? 'destructive' : 'success'}>
                        {row.state}
                      </StatusBadge>
                    </TableCell>
                    <TableCell className="egx-tabular">{row.attempt}</TableCell>
                    <TableCell className="min-w-40 wrap-anywhere whitespace-normal">
                      <span className="block">{row.dataOperationKey ?? '—'}</span>
                      {row.workflowInstanceId && (
                        <span className="block font-mono text-xs text-muted-foreground">
                          <bdi>{row.workflowInstanceId}</bdi>
                        </span>
                      )}
                    </TableCell>
                    <TableCell className="min-w-52 wrap-anywhere whitespace-normal">
                      <span className="block">{row.detail.outcome ?? '—'}</span>
                      <span className="block font-mono text-xs text-muted-foreground">
                        {row.detail.errorCode ?? '—'}
                      </span>
                    </TableCell>
                    <TableCell className="egx-tabular text-xs whitespace-normal">
                      <time dateTime={row.openedAt}>{formatDate(locale, row.openedAt)}</time>
                    </TableCell>
                    <TableCell>
                      {row.state === 'open' ? (
                        <div className="flex flex-wrap gap-1.5">
                          {(['retry', 'cancel', 'resolve'] as const).map(action => (
                            <Button
                              key={action}
                              type="button"
                              size="sm"
                              variant={action === 'cancel' ? 'destructive' : 'outline'}
                              disabled={!trimmed || busy !== null}
                              onClick={() => void act(row.id, action)}
                            >
                              {t(`admin.incidentAction.${action}` as StringKey)}
                            </Button>
                          ))}
                        </div>
                      ) : '—'}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      )}
    </section>
  )
}

export default IncidentsScreen

/** /admin/applications/{slug}/incidents: the route RuntimeApp mounts while the server
 * decides permission through the API (403 shows the no-permission state). */
export function IncidentsPage({ applicationSlug }: { applicationSlug: string }) {
  const { t } = useLocale()
  const [rows, setRows] = useState<IncidentRow[] | null>(null)
  const [nextAfter, setNextAfter] = useState<string | null>(null)
  const [canHandle, setCanHandle] = useState(true)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<StringKey | null>(null)

  const load = useCallback(async () => {
    setLoading(true)
    try {
      const response = await fetch(
        `/api/admin/applications/${encodeURIComponent(applicationSlug)}/incidents?take=50`,
        { credentials: 'same-origin' })
      if (response.status === 401 || response.status === 403) {
        setCanHandle(false)
        setRows([])
        setError(null)
        return
      }
      if (!response.ok) { setError('admin.incidentsLoadFailed'); return }
      const body = await response.json() as { items: IncidentRow[]; nextAfter: string | null }
      setCanHandle(true)
      setError(null)
      setRows(body.items)
      setNextAfter(body.nextAfter)
    } catch {
      setError('admin.incidentsLoadFailed')
    } finally {
      setLoading(false)
    }
  }, [applicationSlug])

  useEffect(() => { void load() }, [load])

  if (loading) {
    return (
      <div className="space-y-3" role="status" aria-live="polite">
        <p className="text-sm text-muted-foreground">{t('common.loading')}</p>
        <Skeleton aria-hidden="true" className="h-28 w-full" />
      </div>
    )
  }
  if (error) {
    return <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>
  }

  const onAction = async (incidentId: string, action: Action, reason: string) => {
    const response = await adminWrite('POST',
      `/api/admin/applications/${encodeURIComponent(applicationSlug)}/incidents/${incidentId}/actions`,
      { action, reason })
    if (response.status === 401 || response.status === 403) { setCanHandle(false); return }
    if (response.status === 409) {
      await load()
      throw new Error('incident_closed')
    }
    if (!response.ok) throw new Error('action_failed')
    await load()
  }

  return (
    <IncidentsScreen
      applicationSlug={applicationSlug}
      canHandle={canHandle}
      incidents={rows ?? []}
      nextAfter={nextAfter}
      onAction={onAction}
    />
  )
}
