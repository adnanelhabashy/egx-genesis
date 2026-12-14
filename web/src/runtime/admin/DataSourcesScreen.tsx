// #246: the Admin lists, creates, tests and rotates Data Sources. The screen handles Secret
// References only; a rotation secret is read from the form at submit and never kept in state
// or rendered, so no credential value reaches the DOM.
import { useEffect, useState, type FormEvent } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { Skeleton } from '../../ui/components/skeleton'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'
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

  if (!canManage) return <Alert variant="destructive"><AlertDescription>{t('admin.noPermission')}</AlertDescription></Alert>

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
    <section aria-labelledby="data-sources-title" className="space-y-6">
      <h2 id="data-sources-title" className="text-xl font-semibold tracking-tight">{t('admin.dataSources')}</h2>
      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      {message && <Alert><AlertDescription role="status">{t(message)}</AlertDescription></Alert>}

      <Card>
        <CardContent className="pt-6">
          <form onSubmit={event => void create(event)} className="grid items-end gap-4 sm:grid-cols-2 lg:grid-cols-4">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceKey')}</span>
              <Input value={form.key} onChange={event => setForm({ ...form, key: event.target.value })} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceName')}</span>
              <Input value={form.name} onChange={event => setForm({ ...form, name: event.target.value })} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceKind')}</span>
              <Input value={form.kind} onChange={event => setForm({ ...form, kind: event.target.value })} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceMode')}</span>
              <select
                value={form.mode}
                onChange={event => setForm({ ...form, mode: event.target.value as CreateFields['mode'] })}
                className="h-9 w-full rounded-md border border-input bg-background px-2 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
              >
                <option value="read_only">{t('admin.dataSourceReadOnly')}</option>
                <option value="read_write">{t('admin.dataSourceReadWrite')}</option>
              </select>
            </label>
            <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium">
              <input type="checkbox" className="size-4 accent-primary" checked={form.isProduction}
                onChange={event => setForm({ ...form, isProduction: event.target.checked })} />
              {t('admin.dataSourceProduction')}
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceReference')}</span>
              <Input value={form.secretReference} onChange={event => setForm({ ...form, secretReference: event.target.value })} />
            </label>
            <label className="space-y-1.5 text-sm font-medium sm:col-span-2">
              <span className="block">{t('admin.dataSourceAllowedHosts')}</span>
              <Input value={form.allowedHosts} onChange={event => setForm({ ...form, allowedHosts: event.target.value })} />
            </label>
            <Button type="submit" className="sm:col-span-2 lg:col-span-4 lg:w-fit">{t('admin.dataSourceCreate')}</Button>
          </form>
        </CardContent>
      </Card>

      {rows === null && !error && (
        <div className="space-y-3">
          <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
          <Skeleton aria-hidden="true" className="h-10 w-full" />
        </div>
      )}
      {rows?.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t('admin.dataSourcesEmpty')}</p>}
      {rows && rows.length > 0 && (
        <Card>
          <CardHeader>
            <CardTitle className="sr-only">{t('admin.dataSources')}</CardTitle>
          </CardHeader>
          <CardContent>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('admin.dataSourceKey')}</TableHead><TableHead>{t('admin.dataSourceName')}</TableHead>
                  <TableHead>{t('admin.dataSourceKind')}</TableHead><TableHead>{t('admin.dataSourceMode')}</TableHead>
                  <TableHead>{t('admin.dataSourceProduction')}</TableHead><TableHead>{t('admin.dataSourceReference')}</TableHead>
                  <TableHead />
                </TableRow>
              </TableHeader>
              <TableBody>
                {rows.map(row => (
                  <TableRow key={row.id}>
                    <TableCell className="font-medium">{row.key}</TableCell>
                    <TableCell>{row.name}</TableCell>
                    <TableCell>{row.kind}</TableCell>
                    <TableCell>{row.mode === 'read_only' ? t('admin.dataSourceReadOnly') : t('admin.dataSourceReadWrite')}</TableCell>
                    <TableCell>{row.isProduction ? '✓' : '—'}</TableCell>
                    <TableCell>{row.secretReference}</TableCell>
                    <TableCell>
                      <div className="space-y-2">
                        <Button size="sm" variant="outline" type="button" onClick={() => void runTest(row)}>{t('admin.dataSourceTest')}</Button>
                        <form onSubmit={event => void rotate(event, row.key)} className="flex flex-wrap items-end gap-2">
                          <label className="space-y-1 text-xs font-medium">
                            <span className="block">{t('admin.dataSourceSecret')}</span>
                            <Input className="h-8 w-36" type="password" name="secret" autoComplete="new-password" required />
                          </label>
                          <Button size="sm" type="submit">{t('admin.dataSourceRotate')}</Button>
                        </form>
                      </div>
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
