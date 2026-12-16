// #217: the Releases screen. Every Release with its publisher, publish time and the kinds
// its Manifest v2 pins; a Rollback that needs a reason; and each host's active Release and
// last refresh result, so a host that missed a refresh is visible before the safety net.
// The server decides every permission: the host table is Admin-only and a Rollback needs a
// Reviewer or an Admin, so both calls may answer 403 and the screen says so.
import { useCallback, useEffect, useState } from 'react'
import { RocketIcon, ServerIcon } from 'lucide-react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
} from '../../ui/components/dialog'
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

interface ManifestPin { kind: string; key: string; version: number }

interface ReleaseRow {
  releaseNo: number
  publishedBy: string
  publishedAt: string
  // A v1 Manifest (before #210) has no Definition pins.
  manifest: { definitions?: ManifestPin[] }
}

interface HostRow { name: string; activeRelease: number | null; lastResult: string }

/** The refresh results the API reports, in the viewer's language; an unknown value stays raw. */
const resultLabels: Record<string, StringKey> = {
  confirmed: 'releases.resultConfirmed',
  failed: 'releases.resultFailed',
  unreachable: 'releases.resultUnreachable',
}

export interface ReleasesScreenProps {
  applicationSlug: string
  canRollback: boolean
}

export default function ReleasesScreen({ applicationSlug, canRollback }: ReleasesScreenProps) {
  const { t, locale } = useLocale()
  const [releases, setReleases] = useState<ReleaseRow[] | null>(null)
  const [releaseError, setReleaseError] = useState<StringKey | null>(null)
  const [hosts, setHosts] = useState<HostRow[] | null>(null)
  const [hostError, setHostError] = useState<StringKey | null>(null)
  const [rollbackTo, setRollbackTo] = useState<number | null>(null)
  const [reason, setReason] = useState('')
  const [rollbackError, setRollbackError] = useState<StringKey | null>(null)

  const design = `/api/design/applications/${encodeURIComponent(applicationSlug)}`

  const loadReleases = useCallback(async () => {
    try {
      const response = await fetch(`${design}/releases`, { credentials: 'same-origin' })
      if (response.status === 403) { setReleaseError('releases.noPermission'); return }
      if (!response.ok) { setReleaseError('releases.loadFailed'); return }
      setReleaseError(null)
      setReleases(((await response.json()) as { releases: ReleaseRow[] }).releases)
    } catch {
      setReleaseError('releases.loadFailed')
    }
  }, [design])

  const loadHosts = useCallback(async () => {
    try {
      const response = await fetch(`/api/admin/hosts?application=${encodeURIComponent(applicationSlug)}`,
        { credentials: 'same-origin' })
      if (response.status === 403) { setHostError('releases.hostAdminOnly'); return }
      if (!response.ok) { setHostError('releases.hostLoadFailed'); return }
      setHostError(null)
      setHosts(((await response.json()) as { hosts: HostRow[] }).hosts)
    } catch {
      setHostError('releases.hostLoadFailed')
    }
  }, [applicationSlug])

  useEffect(() => {
    void loadReleases()
    void loadHosts()
  }, [loadReleases, loadHosts])

  const rollback = async () => {
    if (rollbackTo === null) return
    setRollbackError(null)
    try {
      const response = await adminWrite('POST', `${design}/rollback`,
        { releaseNo: rollbackTo, reason: reason.trim() })
      if (!response.ok) { setRollbackError('releases.rollbackFailed'); return }
      setRollbackTo(null)
      setReason('')
      await loadReleases()
      await loadHosts()
    } catch {
      setRollbackError('releases.rollbackFailed')
    }
  }

  return (
    <section aria-labelledby="releases-title" className="space-y-6">
      <PageHeader
        headingId="releases-title"
        eyebrow={applicationSlug}
        title={t('releases.title')}
      />

      {releaseError && <Alert variant="destructive"><AlertDescription>{t(releaseError)}</AlertDescription></Alert>}
      {releases === null && !releaseError && (
        <Card>
          <CardContent className="space-y-3 pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
            <Skeleton aria-hidden="true" className="h-10 w-full" />
          </CardContent>
        </Card>
      )}
      {releases?.length === 0 && (
        <EmptyState
          icon={<RocketIcon className="size-6" aria-hidden="true" />}
          title={t('releases.empty')}
        />
      )}
      {releases && releases.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('releases.number')}</TableHead>
              <TableHead>{t('releases.publisher')}</TableHead>
              <TableHead>{t('releases.publishedAt')}</TableHead>
              <TableHead>{t('releases.pinnedKinds')}</TableHead>
              <TableHead className="text-end" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {releases.map(release => (
              <TableRow key={release.releaseNo}>
                <TableCell className="egx-tabular font-semibold">{release.releaseNo}</TableCell>
                <TableCell className="font-mono text-xs text-muted-foreground">{release.publishedBy}</TableCell>
                <TableCell className="egx-tabular text-xs text-muted-foreground">{formatDate(locale, release.publishedAt)}</TableCell>
                <TableCell className="text-xs text-muted-foreground">
                  {(release.manifest.definitions ?? [])
                    .map(pin => `${pin.kind}/${pin.key}@${pin.version}`).join(', ')}
                </TableCell>
                <TableCell className="text-end">
                  {canRollback && (
                    <Button size="sm" variant="outline" type="button" onClick={() => { setRollbackError(null); setRollbackTo(release.releaseNo) }}>
                      {t('releases.rollback')}
                    </Button>
                  )}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}

      <Dialog open={rollbackTo !== null} onOpenChange={(open) => { if (!open) setRollbackTo(null) }}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>
              {t('releases.rollbackTo').replace('{release}', String(rollbackTo ?? ''))}
            </DialogTitle>
          </DialogHeader>
          <div className="space-y-4">
            {rollbackError && <Alert variant="destructive"><AlertDescription>{t(rollbackError)}</AlertDescription></Alert>}
            <label htmlFor="rollback-reason" className="block space-y-1.5 text-sm font-medium">
              <span>{t('admin.reason')}</span>
              <Textarea id="rollback-reason" value={reason} onChange={event => setReason(event.target.value)} />
            </label>
            <div className="flex flex-wrap justify-end gap-2">
              <Button type="button" variant="outline" onClick={() => setRollbackTo(null)}>{t('admin.back')}</Button>
              <Button type="button" disabled={!reason.trim()} onClick={() => void rollback()}>
                {t('releases.confirm')}
              </Button>
            </div>
          </div>
        </DialogContent>
      </Dialog>

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="flex items-center gap-2">
            <ServerIcon className="size-4 text-primary" aria-hidden="true" />
            <h3 className="text-base font-semibold">{t('releases.hosts')}</h3>
          </CardTitle>
        </CardHeader>
        <CardContent className="space-y-4 pt-5">
          {hostError && <Alert variant="destructive"><AlertDescription>{t(hostError)}</AlertDescription></Alert>}
          {hosts === null && !hostError && (
            <div className="space-y-3">
              <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
              <Skeleton aria-hidden="true" className="h-10 w-full" />
            </div>
          )}
          {hosts && hosts.length > 0 && (
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('releases.host')}</TableHead>
                  <TableHead>{t('releases.activeRelease')}</TableHead>
                  <TableHead>{t('releases.lastResult')}</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {hosts.map(host => (
                  <TableRow key={host.name}>
                    <TableCell className="font-semibold">{host.name}</TableCell>
                    <TableCell className="egx-tabular">{host.activeRelease ?? '—'}</TableCell>
                    <TableCell>
                      <StatusBadge tone={host.lastResult === 'confirmed' ? 'success' : 'destructive'}>
                        {resultLabels[host.lastResult] ? t(resultLabels[host.lastResult]) : host.lastResult}
                      </StatusBadge>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </CardContent>
      </Card>
    </section>
  )
}
