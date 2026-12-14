// #217: the Releases screen. Every Release with its publisher, publish time and the kinds
// its Manifest v2 pins; a Rollback that needs a reason; and each host's active Release and
// last refresh result, so a host that missed a refresh is visible before the safety net.
// The server decides every permission: the host table is Admin-only and a Rollback needs a
// Reviewer or an Admin, so both calls may answer 403 and the screen says so.
import { useCallback, useEffect, useState } from 'react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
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
    <section aria-labelledby="releases-title">
      <h2 id="releases-title">{t('releases.title')}</h2>
      {releaseError && <p role="alert">{t(releaseError)}</p>}
      {releases === null && !releaseError && <p role="status">{t('common.loading')}</p>}
      {releases?.length === 0 && <p>{t('releases.empty')}</p>}
      {releases && releases.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('releases.number')}</th>
              <th>{t('releases.publisher')}</th>
              <th>{t('releases.publishedAt')}</th>
              <th>{t('releases.pinnedKinds')}</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {releases.map(release => (
              <tr key={release.releaseNo}>
                <td>{release.releaseNo}</td>
                <td>{release.publishedBy}</td>
                <td>{formatDate(locale, release.publishedAt)}</td>
                <td>{(release.manifest.definitions ?? [])
                  .map(pin => `${pin.kind}/${pin.key}@${pin.version}`).join(', ')}</td>
                <td>
                  {canRollback && (
                    <button type="button" onClick={() => { setRollbackError(null); setRollbackTo(release.releaseNo) }}>
                      {t('releases.rollback')}
                    </button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      {rollbackTo !== null && (
        <dialog open aria-label={t('releases.rollbackTo').replace('{release}', String(rollbackTo))}>
          {rollbackError && <p role="alert">{t(rollbackError)}</p>}
          <label>{t('admin.reason')}
            <textarea value={reason} onChange={event => setReason(event.target.value)} />
          </label>
          <button type="button" disabled={!reason.trim()} onClick={() => void rollback()}>
            {t('releases.confirm')}
          </button>
          <button type="button" onClick={() => setRollbackTo(null)}>{t('admin.back')}</button>
        </dialog>
      )}

      <h3>{t('releases.hosts')}</h3>
      {hostError && <p role="alert">{t(hostError)}</p>}
      {hosts === null && !hostError && <p role="status">{t('common.loading')}</p>}
      {hosts && hosts.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('releases.host')}</th>
              <th>{t('releases.activeRelease')}</th>
              <th>{t('releases.lastResult')}</th>
            </tr>
          </thead>
          <tbody>
            {hosts.map(host => (
              <tr key={host.name}>
                <td>{host.name}</td>
                <td>{host.activeRelease ?? '—'}</td>
                <td>{resultLabels[host.lastResult] ? t(resultLabels[host.lastResult]) : host.lastResult}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  )
}
