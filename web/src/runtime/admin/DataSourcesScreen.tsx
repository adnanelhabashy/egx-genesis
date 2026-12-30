// #246, #485: the Admin lists, creates, edits, tests and rotates Data Sources. A secret is read
// from its form at submit and never kept in state or rendered, so no credential value reaches
// the markup.
import { Fragment, useEffect, useId, useState, type FormEvent } from 'react'
import { DatabaseIcon, FlaskConicalIcon, PencilIcon, PlusIcon, RefreshCwIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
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
}

type SettingField = {
  /** The exact settings key the kind's connector reads. */
  key: string
  label: StringKey
  required?: boolean
  /** What the connector assumes when the key is left out. */
  initial?: string
}

const PORT: SettingField = { key: 'port', label: 'admin.dataSourcePort', required: true }
const HOST: SettingField = { key: 'host', label: 'admin.dataSourceHost', required: true }
const DATABASE: SettingField = { key: 'database', label: 'admin.dataSourceDatabase', required: true }
const USERNAME: SettingField = { key: 'username', label: 'admin.dataSourceUsername', required: true }

const KINDS: Record<string, { name: string; fields: SettingField[] }> = {
  postgres: { name: 'PostgreSQL', fields: [HOST, PORT, DATABASE, USERNAME] },
  oracle: { name: 'Oracle', fields: [HOST, PORT, { ...DATABASE, label: 'admin.dataSourceServiceName' }, USERNAME] },
  sqlserver: {
    name: 'SQL Server',
    fields: [{ key: 'server', label: 'admin.dataSourceServer', required: true }, PORT, DATABASE, USERNAME],
  },
  rest: {
    name: 'REST',
    fields: [
      { key: 'scheme', label: 'admin.dataSourceScheme', required: true, initial: 'https' }, HOST, PORT,
      { key: 'basePath', label: 'admin.dataSourceBasePath' },
      { key: 'authHeader', label: 'admin.dataSourceAuthHeader', initial: 'Authorization' },
      { key: 'authScheme', label: 'admin.dataSourceAuthScheme', initial: 'Bearer' },
    ],
  },
  smtp: {
    name: 'SMTP',
    fields: [
      HOST, PORT, { key: 'from', label: 'admin.dataSourceFrom', required: true }, USERNAME,
      // The connector refuses every recipient outside this list, so an empty one cannot send.
      { key: 'allowedRecipientDomains', label: 'admin.dataSourceRecipientDomains', required: true },
    ],
  },
}

const SELECT_CLASS = 'h-10 w-full rounded-lg border border-[var(--control-border)] bg-[var(--input-bg)] px-3 text-sm outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]'

const splitList = (text: string) => text.split(',').map(item => item.trim()).filter(Boolean)

function readSettings(kind: string, data: FormData) {
  // A connector plugin kind (#468) has no settings fields.
  return Object.fromEntries((KINDS[kind]?.fields ?? []).map(({ key }) => {
    const text = String(data.get(key) ?? '').trim()
    if (key === 'port') return [key, Number(text)]
    return [key, key === 'allowedRecipientDomains' ? splitList(text) : text]
  }))
}

/** The connection fields of one kind, read from the form at submit by `readSettings`. */
function SettingsFields({ kind, settings = {} }: { kind: string; settings?: Record<string, unknown> }) {
  const { t } = useLocale()
  return (KINDS[kind]?.fields ?? []).map(({ key, label, required, initial }) => {
    const stored = settings[key] ?? initial ?? ''
    const props = {
      name: key, required, defaultValue: Array.isArray(stored) ? stored.join(', ') : String(stored),
    }
    return (
      <label key={key} className="space-y-1.5 text-sm font-medium">
        <span className="block">{t(label)}</span>
        {key === 'scheme'
          ? <select {...props} className={SELECT_CLASS}><option>https</option><option>http</option></select>
          : <Input {...props} {...(key === 'port' && { type: 'number', min: 1, max: 65535 })} />}
      </label>
    )
  })
}

function AllowedHostsField({ hosts = [] }: { hosts?: string[] }) {
  const { t } = useLocale()
  const hintId = useId()
  return (
    <div className="space-y-1.5 text-sm font-medium sm:col-span-2">
      <label className="block space-y-1.5">
        <span className="block">{t('admin.dataSourceAllowedHosts')}</span>
        <Input name="allowedHosts" defaultValue={hosts.join(', ')} aria-describedby={hintId} />
      </label>
      <p id={hintId} className="text-xs font-normal text-muted-foreground">{t('admin.dataSourceAllowedHostsHint')}</p>
    </div>
  )
}

const EMPTY: CreateFields = {
  key: '', name: '', kind: 'postgres', mode: 'read_only',
  isProduction: false, secretReference: '',
}

const TEST_ERRORS: Record<string, StringKey> = {
  production_source: 'admin.dataSourceProductionBlocked',
  writable_account: 'admin.dataSourceWritable',
  host_not_allowed: 'admin.dataSourceHostNotAllowed',
  unreachable: 'admin.dataSourceUnreachable',
  test_not_supported: 'admin.dataSourceTestNotSupported',
  invalid_settings: 'admin.dataSourceSettingsInvalid',
  secret_store_unavailable: 'admin.dataSourceStoreUnavailable',
}

export function DataSourcesScreen({ applicationId, canManage }: DataSourcesScreenProps) {
  const { t } = useLocale()
  const [rows, setRows] = useState<DataSourceRow[] | null>(null)
  const [pluginKinds, setPluginKinds] = useState<{ key: string; displayName: string }[]>([])
  const [error, setError] = useState<StringKey | null>(null)
  const [message, setMessage] = useState<StringKey | null>(null)
  const [form, setForm] = useState<CreateFields>(EMPTY)
  const [editing, setEditing] = useState<string | null>(null)

  const load = async () => {
    try {
      const [response, kinds] = await Promise.all(['', '/kinds'].map(path => fetch(
        `/api/admin/data-sources${path}?applicationId=${encodeURIComponent(applicationId)}`,
        { credentials: 'same-origin' })))
      if (!response.ok || !kinds.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { items: DataSourceRow[] }
      const plugins = await kinds.json() as { items: { key: string; displayName: string }[] }
      setError(null)
      setRows(body.items)
      setPluginKinds(plugins.items)
    } catch {
      setError('admin.loadFailed')
    }
  }

  useEffect(() => { if (canManage) void load() }, [canManage, applicationId])

  if (!canManage) return <Alert variant="destructive"><AlertDescription>{t('admin.noPermission')}</AlertDescription></Alert>

  const create = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    // React nulls currentTarget after the handler returns, so capture the form up front.
    const element = event.currentTarget
    const data = new FormData(element)
    const secret = String(data.get('secret') ?? '')
    setError(null)
    setMessage(null)
    if (!secret && !form.secretReference.trim()) { setError('admin.dataSourceSecretNeeded'); return }
    const response = await adminWrite('POST', '/api/admin/data-sources', {
      applicationId,
      key: form.key.trim(),
      name: form.name.trim(),
      kind: form.kind,
      mode: form.mode,
      isProduction: form.isProduction,
      secretReference: form.secretReference.trim() || null,
      ...(secret && { secret }),
      allowedHosts: splitList(String(data.get('allowedHosts') ?? '')),
      settings: readSettings(form.kind, data),
    })
    // Like Rotate: the secret leaves the page whatever the answer was.
    const secretInput = element.elements.namedItem('secret') as HTMLInputElement
    secretInput.value = ''
    if (response.status === 409) { setError('admin.dataSourceKeyTaken'); return }
    if (response.status === 400) {
      const refusal = await response.json().catch(() => ({})) as { error?: string }
      setError(refusal.error === 'connector_kind_disabled' ? 'admin.dataSourceKindDisabled' : 'admin.dataSourceInvalid')
      return
    }
    if (!response.ok) { setError('admin.dataSourceWriteFailed'); return }
    element.reset()
    setForm(EMPTY)
    await load()
  }

  const save = async (event: FormEvent<HTMLFormElement>, row: DataSourceRow) => {
    event.preventDefault()
    const data = new FormData(event.currentTarget)
    setError(null)
    setMessage(null)
    const response = await adminWrite('PATCH', `/api/admin/data-sources/${encodeURIComponent(row.key)}`, {
      applicationId,
      allowedHosts: splitList(String(data.get('allowedHosts') ?? '')),
      ...(KINDS[row.kind] && { settings: readSettings(row.kind, data) }),
    })
    if (response.status === 400) { setError('admin.dataSourceInvalid'); return }
    if (!response.ok) { setError('admin.dataSourceWriteFailed'); return }
    // The form closes: keyboard focus goes back to the button that opened it.
    document.getElementById(`edit-${row.id}`)?.focus()
    setEditing(null)
    setMessage('admin.dataSourceSaved')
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
      <PageHeader
        headingId="data-sources-title"
        eyebrow={t('admin.title')}
        title={t('admin.dataSources')}
      />

      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      {message && <Alert variant="success"><AlertDescription role="status">{t(message)}</AlertDescription></Alert>}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="text-sm font-semibold">{t('admin.dataSourceCreate')}</CardTitle>
        </CardHeader>
        <CardContent className="pt-5">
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
              <select value={form.kind} onChange={event => setForm({ ...form, kind: event.target.value })}
                className={SELECT_CLASS}>
                {Object.entries(KINDS).map(([kind, { name }]) => <option key={kind} value={kind}>{name}</option>)}
                {pluginKinds.map(({ key, displayName }) => <option key={key} value={key}>{displayName}</option>)}
              </select>
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceMode')}</span>
              <select
                value={form.mode}
                onChange={event => setForm({ ...form, mode: event.target.value as CreateFields['mode'] })}
                className={SELECT_CLASS}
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
            <SettingsFields kind={form.kind} />
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourcePassword')}</span>
              <Input type="password" name="secret" autoComplete="new-password" />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.dataSourceReference')}</span>
              <Input value={form.secretReference} onChange={event => setForm({ ...form, secretReference: event.target.value })} />
            </label>
            <AllowedHostsField />
            <Button type="submit" className="sm:col-span-2 lg:col-span-4 lg:w-fit">
              <PlusIcon className="size-4" aria-hidden="true" />
              <span>{t('admin.dataSourceCreate')}</span>
            </Button>
          </form>
        </CardContent>
      </Card>

      {rows === null && !error && (
        <Card>
          <CardContent className="space-y-3 pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
          </CardContent>
        </Card>
      )}
      {rows?.length === 0 && (
        <EmptyState
          icon={<DatabaseIcon className="size-6" aria-hidden="true" />}
          title={t('admin.dataSourcesEmpty')}
        />
      )}
      {rows && rows.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('admin.dataSourceName')} / {t('admin.dataSourceKey')}</TableHead>
              <TableHead>{t('admin.dataSourceKind')}</TableHead>
              <TableHead>{t('admin.dataSourceMode')}</TableHead>
              <TableHead>{t('admin.dataSourceProduction')}</TableHead>
              <TableHead>{t('admin.dataSourceReference')}</TableHead>
              <TableHead>{t('admin.actions')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map(row => (
              <Fragment key={row.id}>
              <TableRow>
                <TableCell className="min-w-40 wrap-anywhere whitespace-normal">
                  <span className="block font-medium">{row.name}</span>
                  <span className="block font-mono text-xs text-muted-foreground"><bdi>{row.key}</bdi></span>
                </TableCell>
                <TableCell className="min-w-28 wrap-anywhere whitespace-normal">{row.kind}</TableCell>
                <TableCell>
                  <StatusBadge tone={row.mode === 'read_only' ? 'info' : 'gold'}>
                    {row.mode === 'read_only' ? t('admin.dataSourceReadOnly') : t('admin.dataSourceReadWrite')}
                  </StatusBadge>
                </TableCell>
                <TableCell>{row.isProduction ? '✓' : '—'}</TableCell>
                <TableCell className="min-w-40 font-mono text-xs break-all whitespace-normal text-muted-foreground">
                  <bdi>{row.secretReference}</bdi>
                </TableCell>
                <TableCell>
                  <div className="space-y-2">
                    <Button size="sm" variant="outline" type="button" onClick={() => void runTest(row)}>
                      <FlaskConicalIcon className="size-3.5" aria-hidden="true" />
                      <span>{t('admin.dataSourceTest')}</span>
                    </Button>
                    <Button size="sm" variant="outline" type="button" className="ms-2" id={`edit-${row.id}`}
                      aria-label={`${t('admin.dataSourceEdit')} ${row.key}`} aria-expanded={editing === row.id}
                      onClick={() => setEditing(editing === row.id ? null : row.id)}>
                      <PencilIcon className="size-3.5" aria-hidden="true" />
                      <span>{t('admin.dataSourceEdit')}</span>
                    </Button>
                    <form onSubmit={event => void rotate(event, row.key)} className="flex flex-wrap items-end gap-2">
                      <label className="space-y-1 text-xs font-medium">
                        <span className="block">{t('admin.dataSourceSecret')}</span>
                        <Input className="h-8 w-36" type="password" name="secret" autoComplete="new-password" required />
                      </label>
                      <Button size="sm" type="submit">
                        <RefreshCwIcon className="size-3.5" aria-hidden="true" />
                        <span>{t('admin.dataSourceRotate')}</span>
                      </Button>
                    </form>
                  </div>
                </TableCell>
              </TableRow>
              {editing === row.id && (
                <TableRow>
                  <TableCell colSpan={6}>
                    <form aria-label={`${t('admin.dataSourceEdit')} ${row.key}`}
                      onSubmit={event => void save(event, row)}
                      className="grid items-end gap-4 sm:grid-cols-2 lg:grid-cols-4">
                      <SettingsFields kind={row.kind} settings={JSON.parse(row.settings) as Record<string, unknown>} />
                      <AllowedHostsField hosts={row.allowedHosts} />
                      <Button size="sm" type="submit" className="w-fit">{t('admin.dataSourceSave')}</Button>
                    </form>
                  </TableCell>
                </TableRow>
              )}
              </Fragment>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}
