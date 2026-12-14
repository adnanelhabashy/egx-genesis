// #246: the Admin lists, creates, tests and rotates Data Sources. The screen handles Secret
// References only; a rotation secret is read from the form at submit and never kept in state
// or rendered, so no credential value reaches the DOM.
import { useEffect, useState, type FormEvent } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { adminWrite } from './adminApi'

export type DataSourcesScreenProps = {
  applicationId: string
  canManage: boolean
}

export type DataSourceRow = {
  id: string
  applicationId: string
  key: string
  name: string
  kind: string
  mode: 'read_only' | 'read_write'
  isProduction: boolean
  secretReference: string
  allowedHosts: string[]
  settings: string
}

type CreateFields = {
  key: string
  name: string
  kind: string
  mode: 'read_only' | 'read_write'
  isProduction: boolean
  secretReference: string
  allowedHosts: string
}

const EMPTY: CreateFields = {
  key: '', name: '', kind: 'postgres', mode: 'read_only',
  isProduction: false, secretReference: '', allowedHosts: '',
}

const TEST_ERRORS: Record<string, StringKey> = {
  production_source: 'admin.dataSourceProductionBlocked',
  writable_account: 'admin.dataSourceWritable',
  host_not_allowed: 'admin.dataSourceHostNotAllowed',
  unreachable: 'admin.dataSourceUnreachable',
  secret_store_unavailable: 'admin.dataSourceStoreUnavailable',
}

export function DataSourcesScreen({ applicationId, canManage }: DataSourcesScreenProps) {
  const { t } = useLocale()
  const [rows, setRows] = useState<DataSourceRow[] | null>(null)
  const [error, setError] = useState<StringKey | null>(null)
  const [message, setMessage] = useState<StringKey | null>(null)
  const [form, setForm] = useState<CreateFields>(EMPTY)

  const load = async () => {
    try {
      const response = await fetch(
        `/api/admin/data-sources?applicationId=${encodeURIComponent(applicationId)}`,
        { credentials: 'same-origin' })
      if (!response.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { items: DataSourceRow[] }
      setError(null)
      setRows(body.items)
    } catch {
      setError('admin.loadFailed')
    }
  }

  useEffect(() => { if (canManage) void load() }, [canManage, applicationId])

  if (!canManage) return <p role="alert">{t('admin.noPermission')}</p>

  const create = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    setError(null)
    setMessage(null)
    const response = await adminWrite('POST', '/api/admin/data-sources', {
      applicationId,
      key: form.key.trim(),
      name: form.name.trim(),
      kind: form.kind.trim(),
      mode: form.mode,
      isProduction: form.isProduction,
      secretReference: form.secretReference.trim() || null,
      allowedHosts: form.allowedHosts.split(',').map(host => host.trim()).filter(Boolean),
      settings: {},
    })
    if (response.status === 409) { setError('admin.dataSourceKeyTaken'); return }
    if (response.status === 400) { setError('admin.dataSourceInvalid'); return }
    if (!response.ok) { setError('admin.dataSourceWriteFailed'); return }
    setForm(EMPTY)
    await load()
  }

  const runTest = async (row: DataSourceRow) => {
    setError(null)
    setMessage(null)
    const response = await adminWrite('POST',
      `/api/admin/data-sources/${encodeURIComponent(row.key)}/test`, { applicationId })
    if (response.ok) {
      const body = await response.json() as { writesRefused: boolean }
      setMessage(body.writesRefused ? 'admin.dataSourceWritesRefused' : 'admin.dataSourceWritesAllowed')
      return
    }
    const body = await response.json().catch(() => ({})) as { error?: string }
    setError(TEST_ERRORS[body.error ?? ''] ?? 'admin.dataSourceWriteFailed')
  }

  const rotate = async (event: FormEvent<HTMLFormElement>, key: string) => {
    event.preventDefault()
    // React nulls currentTarget after the handler returns, so capture the form up front.
    const form = event.currentTarget
    const secret = String(new FormData(form).get('secret') ?? '')
    if (!secret) return
    setError(null)
    setMessage(null)
    const response = await adminWrite('PATCH', `/api/admin/data-sources/${encodeURIComponent(key)}`,
      { applicationId, secret })
    form.reset()
    if (!response.ok) { setError('admin.dataSourceWriteFailed'); return }
    setMessage('admin.dataSourceRotated')
  }

  return (
    <section aria-labelledby="data-sources-title">
      <h2 id="data-sources-title">{t('admin.dataSources')}</h2>
      {error && <p role="alert">{t(error)}</p>}
      {message && <p role="status">{t(message)}</p>}

      <form onSubmit={event => void create(event)}>
        <label>{t('admin.dataSourceKey')} <input value={form.key}
          onChange={event => setForm({ ...form, key: event.target.value })} required /></label>{' '}
        <label>{t('admin.dataSourceName')} <input value={form.name}
          onChange={event => setForm({ ...form, name: event.target.value })} required /></label>{' '}
        <label>{t('admin.dataSourceKind')} <input value={form.kind}
          onChange={event => setForm({ ...form, kind: event.target.value })} required /></label>{' '}
        <label>{t('admin.dataSourceMode')}
          <select value={form.mode} onChange={event => setForm({
            ...form, mode: event.target.value as CreateFields['mode'],
          })}>
            <option value="read_only">{t('admin.dataSourceReadOnly')}</option>
            <option value="read_write">{t('admin.dataSourceReadWrite')}</option>
          </select>
        </label>{' '}
        <label><input type="checkbox" checked={form.isProduction}
          onChange={event => setForm({ ...form, isProduction: event.target.checked })} />{' '}
          {t('admin.dataSourceProduction')}</label>{' '}
        <label>{t('admin.dataSourceReference')} <input value={form.secretReference}
          onChange={event => setForm({ ...form, secretReference: event.target.value })} /></label>{' '}
        <label>{t('admin.dataSourceAllowedHosts')} <input value={form.allowedHosts}
          onChange={event => setForm({ ...form, allowedHosts: event.target.value })} /></label>{' '}
        <button type="submit">{t('admin.dataSourceCreate')}</button>
      </form>

      {rows === null && !error && <p role="status">{t('common.loading')}</p>}
      {rows?.length === 0 && <p>{t('admin.dataSourcesEmpty')}</p>}
      {rows && rows.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('admin.dataSourceKey')}</th><th>{t('admin.dataSourceName')}</th>
              <th>{t('admin.dataSourceKind')}</th><th>{t('admin.dataSourceMode')}</th>
              <th>{t('admin.dataSourceProduction')}</th><th>{t('admin.dataSourceReference')}</th>
              <th />
            </tr>
          </thead>
          <tbody>
            {rows.map(row => (
              <tr key={row.id}>
                <td>{row.key}</td>
                <td>{row.name}</td>
                <td>{row.kind}</td>
                <td>{row.mode === 'read_only' ? t('admin.dataSourceReadOnly') : t('admin.dataSourceReadWrite')}</td>
                <td>{row.isProduction ? '✓' : '—'}</td>
                <td>{row.secretReference}</td>
                <td>
                  <button type="button" onClick={() => void runTest(row)}>{t('admin.dataSourceTest')}</button>
                  <form onSubmit={event => void rotate(event, row.key)}>
                    <label>{t('admin.dataSourceSecret')}{' '}
                      <input type="password" name="secret" autoComplete="new-password" required />
                    </label>{' '}
                    <button type="submit">{t('admin.dataSourceRotate')}</button>
                  </form>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  )
}
