// #74 / ADR-0006: the Admin's running-instance list. Filter by Release, step and state,
// then cancel or restart the selected instances with a reason. Every write is Admin-only and
// audited server-side; the worker performs the Elsa cancel and the restart start.
import { useCallback, useEffect, useState } from 'react'
import { WorkflowIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { csrfToken } from '../../csrf'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { EmptyState } from '../../ui/components/page-header'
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

export type InstanceRow = {
  instanceId: string; releaseNo: number; currentStep: string | null; state: string;
  recordId: string; startedAt: string; finishedAt: string | null;
  cancelledAt: string | null; cancelledBy: string | null;
}

export type InstancesScreenProps = {
  applicationId: string;
  fetcher?: typeof fetch;
}

type Outcome = 'cancelled' | 'started' | 'already_finished' | 'not_found'

function instanceTone(state: string) {
  if (state === 'Running') return 'info' as const
  if (state === 'Finished') return 'success' as const
  if (state === 'Faulted') return 'destructive' as const
  return 'neutral' as const
}

export function InstancesScreen({ applicationId, fetcher = fetch }: InstancesScreenProps) {
  const { t } = useLocale()
  const [release, setRelease] = useState('')
  const [step, setStep] = useState('')
  const [state, setState] = useState('')
  const [rows, setRows] = useState<InstanceRow[] | null>(null)
  const [selected, setSelected] = useState<string[]>([])
  const [reason, setReason] = useState('')
  const [outcomes, setOutcomes] = useState<Record<string, Outcome>>({})
  const [error, setError] = useState<StringKey | null>(null)

  const load = useCallback(async () => {
    const query = new URLSearchParams({ take: '50', skip: '0' })
    if (release) query.set('release', release)
    if (step) query.set('step', step)
    if (state) query.set('state', state)
    try {
      const response = await fetcher(`/api/admin/applications/${applicationId}/instances?${query}`,
        { credentials: 'same-origin' })
      if (response.status === 401 || response.status === 403) { setError('admin.noPermission'); return }
      if (!response.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { items: InstanceRow[] }
      setError(null)
      setRows(body.items)
    } catch {
      setError('admin.loadFailed')
    }
  }, [applicationId, release, step, state, fetcher])

  useEffect(() => { void load() }, [load])

  const act = async (action: 'cancel' | 'restart') => {
    setError(null)
    try {
      const response = await fetcher(`/api/admin/applications/${applicationId}/instances/${action}`, {
        method: 'POST', credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify(action === 'restart'
          ? { instanceIds: selected, reason, idempotencyKey: crypto.randomUUID() }
          : { instanceIds: selected, reason }),
      })
      if (response.status === 401 || response.status === 403) { setError('admin.noPermission'); return }
      if (!response.ok) { setError('admin.actionFailed'); return }
      const body = await response.json() as { results: { instanceId: string; outcome: Outcome }[] }
      const result: Record<string, Outcome> = {}
      for (const item of body.results) result[item.instanceId] = item.outcome
      setOutcomes(current => ({ ...current, ...result }))
      setRows(current => current?.map(row =>
        result[row.instanceId] === 'cancelled' ? { ...row, state: 'Cancelled' } : row) ?? null)
      setSelected([])
      setReason('')
    } catch {
      setError('admin.actionFailed')
    }
  }

  return (
    <Card>
      <CardHeader className="flex flex-row flex-wrap items-end justify-between gap-4 border-b border-border pb-4">
        <CardTitle className="flex items-center gap-2">
          <WorkflowIcon className="size-4 text-primary" aria-hidden="true" />
          <h3 id="admin-instances-title" className="text-base font-semibold">{t('admin.instances')}</h3>
        </CardTitle>
        <div className="flex flex-wrap items-end gap-3">
          <label className="space-y-1 text-xs font-medium">
            <span className="block">{t('admin.release')}</span>
            <Input className="egx-tabular h-9 w-24" inputMode="numeric" value={release}
              onChange={event => setRelease(event.target.value)} />
          </label>
          <label className="space-y-1 text-xs font-medium">
            <span className="block">{t('admin.step')}</span>
            <Input className="h-9 w-32" value={step} onChange={event => setStep(event.target.value)} />
          </label>
          <label className="space-y-1 text-xs font-medium">
            <span className="block">{t('admin.state')}</span>
            <select
              value={state}
              onChange={event => setState(event.target.value)}
              className="h-9 rounded-lg border border-[var(--control-border)] bg-[var(--input-bg)] px-2.5 text-sm outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
            >
              <option value="">{t('admin.anyState')}</option>
              <option value="Running">Running</option>
              <option value="Finished">Finished</option>
              <option value="Cancelled">Cancelled</option>
              <option value="Faulted">Faulted</option>
            </select>
          </label>
        </div>
      </CardHeader>
      <CardContent className="space-y-4 pt-5">
        {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
        {rows === null && !error && (
          <div className="space-y-3">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
          </div>
        )}
        {rows?.length === 0 && (
          <EmptyState
            icon={<WorkflowIcon className="size-6" aria-hidden="true" />}
            title={t('admin.noInstances')}
          />
        )}
        {rows && rows.length > 0 && (
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>{t('admin.select')}</TableHead>
                <TableHead>{t('admin.release')}</TableHead>
                <TableHead>{t('admin.step')}</TableHead>
                <TableHead>{t('admin.state')}</TableHead>
                <TableHead>{t('admin.record')}</TableHead>
                <TableHead>{t('admin.outcome')}</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {rows.map(row => (
                <TableRow key={row.instanceId}>
                  <TableCell>
                    <input type="checkbox" className="size-4 accent-primary" aria-label={row.instanceId}
                      checked={selected.includes(row.instanceId)}
                      onChange={event => setSelected(current => event.target.checked
                        ? [...current, row.instanceId]
                        : current.filter(id => id !== row.instanceId))} />
                  </TableCell>
                  <TableCell className="egx-tabular font-semibold">{row.releaseNo}</TableCell>
                  <TableCell>{row.currentStep ?? '—'}</TableCell>
                  <TableCell>
                    <StatusBadge tone={instanceTone(row.state)}>{row.state}</StatusBadge>
                  </TableCell>
                  <TableCell className="font-mono text-xs text-muted-foreground">{row.recordId}</TableCell>
                  <TableCell>{outcomes[row.instanceId] ? t(`admin.outcome.${outcomes[row.instanceId]}` as StringKey) : '—'}</TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
        {selected.length > 0 && (
          <div role="group" aria-labelledby="admin-instances-actions" className="space-y-3 rounded-xl border border-border bg-muted/40 p-4">
            <h4 id="admin-instances-actions" className="text-sm font-semibold">{t('admin.bulkActions')}</h4>
            <label className="block space-y-1.5 text-sm font-medium">
              <span>{t('admin.reason')}</span>
              <Textarea value={reason} onChange={event => setReason(event.target.value)} required />
            </label>
            <div className="flex flex-wrap gap-2">
              <Button type="button" variant="destructive" disabled={!reason.trim()} onClick={() => void act('cancel')}>
                {t('admin.cancelInstances')}
              </Button>
              <Button type="button" disabled={!reason.trim()} onClick={() => void act('restart')}>
                {t('admin.restartInstances')}
              </Button>
            </div>
          </div>
        )}
      </CardContent>
    </Card>
  )
}
