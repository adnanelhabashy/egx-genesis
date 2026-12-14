// #74 / ADR-0006: the Admin's running-instance list. Filter by Release, step and state,
// then cancel or restart the selected instances with a reason. Every write is Admin-only and
// audited server-side; the worker performs the Elsa cancel and the restart start.
import { useCallback, useEffect, useState } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { csrfToken } from '../../csrf'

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
    <section aria-labelledby="admin-instances-title">
      <h3 id="admin-instances-title">{t('admin.instances')}</h3>
      {error && <p role="alert">{t(error)}</p>}
      <div>
        <label>{t('admin.release')} <input inputMode="numeric" value={release}
          onChange={event => setRelease(event.target.value)} /></label>{' '}
        <label>{t('admin.step')} <input value={step}
          onChange={event => setStep(event.target.value)} /></label>{' '}
        <label>{t('admin.state')} <select value={state} onChange={event => setState(event.target.value)}>
          <option value="">{t('admin.anyState')}</option>
          <option value="Running">Running</option>
          <option value="Finished">Finished</option>
          <option value="Cancelled">Cancelled</option>
          <option value="Faulted">Faulted</option>
        </select></label>
      </div>
      {rows === null && !error && <p role="status">{t('common.loading')}</p>}
      {rows?.length === 0 && <p>{t('admin.noInstances')}</p>}
      {rows && rows.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('admin.select')}</th>
              <th>{t('admin.release')}</th><th>{t('admin.step')}</th><th>{t('admin.state')}</th>
              <th>{t('admin.record')}</th><th>{t('admin.outcome')}</th>
            </tr>
          </thead>
          <tbody>
            {rows.map(row => (
              <tr key={row.instanceId}>
                <td><input type="checkbox" aria-label={row.instanceId}
                  checked={selected.includes(row.instanceId)}
                  onChange={event => setSelected(current => event.target.checked
                    ? [...current, row.instanceId]
                    : current.filter(id => id !== row.instanceId))} /></td>
                <td>{row.releaseNo}</td>
                <td>{row.currentStep ?? '—'}</td>
                <td>{row.state}</td>
                <td>{row.recordId}</td>
                <td>{outcomes[row.instanceId] ? t(`admin.outcome.${outcomes[row.instanceId]}` as StringKey) : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {selected.length > 0 && (
        <div role="group" aria-labelledby="admin-instances-actions">
          <h4 id="admin-instances-actions">{t('admin.bulkActions')}</h4>
          <label>{t('admin.reason')} <textarea value={reason}
            onChange={event => setReason(event.target.value)} required /></label>
          <button type="button" disabled={!reason.trim()} onClick={() => void act('cancel')}>
            {t('admin.cancelInstances')}
          </button>{' '}
          <button type="button" disabled={!reason.trim()} onClick={() => void act('restart')}>
            {t('admin.restartInstances')}
          </button>
        </div>
      )}
    </section>
  )
}
