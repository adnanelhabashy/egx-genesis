// #215 (ADR-0035): offboarding inside the Runtime bundle. The leaver's open tasks come from
// #177's admin task routes; Membership and Application Role grants from #174. Delegations
// (#84) and tokens (#88-a) stay out until their routes exist.
import { useCallback, useEffect, useState } from 'react'
import { ArrowLeftIcon, InboxIcon, UserMinusIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { EmptyState, PageHeader } from '../../ui/components/page-header'
import { Skeleton } from '../../ui/components/skeleton'
import { StatusBadge, taskStateTone } from '../../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'
import { Textarea } from '../../ui/components/textarea'
import { AdminGate } from './AdminApp'
import { adminWrite } from './adminApi'
import { UserGroupPicker } from './UserGroupPicker'
import { useDirectorySearch } from './useDirectorySearch'

type AdminApplication = { id: string; slug: string; name: string }
type AdminTaskRow = { id: string; applicationId: string; name: string; state: string; revision: number }
type Membership = { userId: string; creator: boolean; reviewer: boolean }
type AppRow = { application: AdminApplication; membership: Membership | null; roles: string[] }

export type OffboardScreenProps = { userId: string }

export function OffboardScreen({ userId }: OffboardScreenProps) {
  const { t } = useLocale()
  const directory = useDirectorySearch()
  const [toUserId, setToUserId] = useState('')
  const [toUserName, setToUserName] = useState('')
  const [reason, setReason] = useState('')
  const [tasks, setTasks] = useState<AdminTaskRow[] | null>(null)
  const [rows, setRows] = useState<AppRow[]>([])
  const [revokedRoles, setRevokedRoles] = useState<string[]>([])
  const [error, setError] = useState<StringKey | null>(null)
  const [done, setDone] = useState(false)

  const load = useCallback(async () => {
    try {
      const applicationsResponse = await fetch('/api/admin/applications', { credentials: 'same-origin' })
      if (!applicationsResponse.ok) { setError('admin.loadFailed'); return }
      const applications = ((await applicationsResponse.json()) as { items: AdminApplication[] }).items
      const loaded = await Promise.all(applications.map(async application => {
        const query = new URLSearchParams({ application: application.id, assignee: userId })
        const [tasksResponse, membershipsResponse, rolesResponse] = await Promise.all([
          fetch(`/api/admin/tasks?${query}`, { credentials: 'same-origin' }),
          fetch(`/api/admin/applications/${encodeURIComponent(application.slug)}/memberships`,
            { credentials: 'same-origin' }),
          fetch(`/api/admin/applications/${encodeURIComponent(application.slug)}/roles`,
            { credentials: 'same-origin' }),
        ])
        if (!tasksResponse.ok || !membershipsResponse.ok || !rolesResponse.ok)
          throw new Error('An Admin read failed.')
        const leaverTasks = ((await tasksResponse.json()) as AdminTaskRow[])
          .filter(task => task.state !== 'Completed')
        const memberships = ((await membershipsResponse.json()) as { memberships: Membership[] }).memberships
        const roles = ((await rolesResponse.json()) as { roles: { name: string }[] }).roles
        return {
          application,
          tasks: leaverTasks,
          membership: memberships.find(membership => membership.userId === userId) ?? null,
          roles: roles.map(role => role.name),
        }
      }))
      // The API returns rows in Application id order; keep the same order as the list.
      loaded.sort((left, right) => left.application.slug.localeCompare(right.application.slug))
      setError(null)
      setRows(loaded.map(row => ({ application: row.application, membership: row.membership, roles: row.roles })))
      setTasks(loaded.flatMap(row => row.tasks))
    } catch {
      setError('admin.loadFailed')
    }
  }, [userId])

  useEffect(() => { void load() }, [load])

  const run = async (actions: () => Promise<Response[]>) => {
    setError(null)
    setDone(false)
    try {
      const responses = await actions()
      if (responses.some(response => !response.ok)) { setError('admin.offboardFailed'); return }
      setDone(true)
      await load()
    } catch {
      setError('admin.offboardFailed')
    }
  }

  const reassignAll = () => run(async () => {
    const byApplication = new Map<string, string[]>()
    for (const task of tasks ?? [])
      byApplication.set(task.applicationId, [...(byApplication.get(task.applicationId) ?? []), task.id])
    return Promise.all([...byApplication].map(([applicationId, taskIds]) =>
      adminWrite('POST', '/api/admin/tasks/reassign',
        { applicationId, taskIds, assigneeId: toUserId, reason: reason.trim() })))
  })

  const forceReleaseAll = () => run(async () => Promise.all((tasks ?? []).map(task =>
    adminWrite('POST', `/api/admin/tasks/${encodeURIComponent(task.id)}/force-release`,
      { applicationId: task.applicationId, revision: task.revision, reason: reason.trim() }))))

  const revokeMembership = async (application: AdminApplication) => {
    setError(null)
    try {
      const response = await adminWrite('DELETE',
        `/api/admin/applications/${encodeURIComponent(application.slug)}/memberships/${encodeURIComponent(userId)}`)
      if (!response.ok) setError('admin.grantFailed')
      else await load()
    } catch {
      setError('admin.grantFailed')
    }
  }

  const revokeRole = async (application: AdminApplication, role: string) => {
    setError(null)
    try {
      const response = await adminWrite('DELETE',
        `/api/admin/applications/${encodeURIComponent(application.slug)}/roles/${encodeURIComponent(role)}`
        + `/grants/user/${encodeURIComponent(userId)}`)
      if (!response.ok) { setError('admin.grantFailed'); return }
      setRevokedRoles(previous => [...previous, `${application.id}:${role}`])
    } catch {
      setError('admin.grantFailed')
    }
  }

  return (
    <section aria-labelledby="admin-offboard-title" className="space-y-6">
      <PageHeader
        headingId="admin-offboard-title"
        eyebrow={t('admin.title')}
        title={t('admin.offboard')}
      />

      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      {done && <Alert variant="success"><AlertDescription role="status">{t('admin.offboardDone')}</AlertDescription></Alert>}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle><h3 className="text-base font-semibold">{t('admin.tasks')}</h3></CardTitle>
        </CardHeader>
        <CardContent className="pt-5">
          {tasks === null && !error && (
            <div className="space-y-3">
              <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
              <Skeleton aria-hidden="true" className="h-10 w-full" />
            </div>
          )}
          {tasks?.length === 0 && (
            <EmptyState
              icon={<InboxIcon className="size-6" aria-hidden="true" />}
              title={t('admin.noTasks')}
            />
          )}
          {tasks && tasks.length > 0 && (
            <Table>
              <TableHeader><TableRow><TableHead>{t('admin.name')}</TableHead><TableHead>{t('admin.state')}</TableHead></TableRow></TableHeader>
              <TableBody>
                {tasks.map(task => {
                  const tone = taskStateTone(task.state)
                  return (
                    <TableRow key={task.id}>
                      <TableCell className="font-semibold">{task.name}</TableCell>
                      <TableCell><StatusBadge tone={tone.tone} icon={tone.icon}>{task.state}</StatusBadge></TableCell>
                    </TableRow>
                  )
                })}
              </TableBody>
            </Table>
          )}
        </CardContent>
      </Card>

      <div className="grid gap-4 lg:grid-cols-2">
        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle><h3 className="text-base font-semibold">{t('admin.membership')}</h3></CardTitle>
          </CardHeader>
          <CardContent className="space-y-2 pt-5">
            {rows.filter(row => row.membership).map(row => (
              <div key={row.application.id} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-border bg-muted/30 px-3.5 py-2.5 text-sm">
                <span className="font-medium">{row.application.name}</span>
                <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(row.application)}>
                  {t('admin.revokeMembership')}
                </Button>
              </div>
            ))}
          </CardContent>
        </Card>

        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle><h3 className="text-base font-semibold">{t('admin.rolesHeld')}</h3></CardTitle>
          </CardHeader>
          <CardContent className="space-y-2 pt-5">
            {rows.map(row => row.roles.map(role => (
              <div key={`${row.application.id}:${role}`} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-border bg-muted/30 px-3.5 py-2.5 text-sm">
                <span className="font-medium">{row.application.name}: {role}</span>
                <Button size="sm" variant="outline" type="button" disabled={revokedRoles.includes(`${row.application.id}:${role}`)}
                  onClick={() => void revokeRole(row.application, role)}>
                  {t('admin.revokeRole')}
                </Button>
              </div>
            )))}
          </CardContent>
        </Card>
      </div>

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle><h3 className="text-base font-semibold">{t('admin.reassignTarget')}</h3></CardTitle>
        </CardHeader>
        <CardContent className="space-y-4 pt-5">
          <UserGroupPicker items={directory.items} loading={directory.loading}
            error={directory.error ? t(directory.error) : null}
            onQueryChange={query => void directory.search(query)}
            onPick={item => {
              if (item.kind !== 'user') return
              setToUserId(item.id)
              setToUserName(item.displayName)
            }} />
          {toUserId && (
            <p className="rounded-lg border border-[var(--primary-border)] bg-[var(--primary-soft)] px-3 py-2 text-sm font-medium text-primary">
              {t('admin.picked').replace('{name}', toUserName)}
            </p>
          )}

          <label className="block space-y-1.5 text-sm font-medium">
            <span>{t('admin.reason')}</span>
            <Textarea value={reason} onChange={event => setReason(event.target.value)} />
          </label>
          <div className="flex flex-wrap gap-2">
            <Button type="button" disabled={!reason.trim() || !toUserId || (tasks?.length ?? 0) === 0}
              onClick={() => void reassignAll()}>
              {t('admin.reassignOpen')}
            </Button>
            <Button type="button" variant="outline" disabled={!reason.trim() || (tasks?.length ?? 0) === 0}
              onClick={() => void forceReleaseAll()}>
              {t('admin.forceRelease')}
            </Button>
          </div>
        </CardContent>
      </Card>
    </section>
  )
}

/** /admin/offboard: pick the leaver first, then act on their open work. */
export function AdminOffboard() {
  const { t } = useLocale()
  const directory = useDirectorySearch()
  const [userId, setUserId] = useState<string | null>(null)

  return (
    <AdminGate>
      {userId ? (
        <div className="space-y-4">
          <Button type="button" variant="outline" size="sm" onClick={() => setUserId(null)}>
            <ArrowLeftIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
            <span>{t('admin.back')}</span>
          </Button>
          <OffboardScreen userId={userId} />
        </div>
      ) : (
        <section className="space-y-6">
          <PageHeader
            headingId="admin-leaver-title"
            eyebrow={t('admin.offboard')}
            title={t('admin.leaver')}
            description={t('admin.leaverHint')}
          />
          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="flex items-center gap-2 text-base font-semibold">
                <UserMinusIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('admin.search')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="pt-5">
              <UserGroupPicker items={directory.items} loading={directory.loading}
                error={directory.error ? t(directory.error) : null}
                onQueryChange={query => void directory.search(query)}
                onPick={item => { if (item.kind === 'user') setUserId(item.id) }} />
            </CardContent>
          </Card>
        </section>
      )}
    </AdminGate>
  )
}
