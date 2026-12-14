// #215 (ADR-0035): offboarding inside the Runtime bundle. The leaver's open tasks come from
// #177's admin task routes; Membership and Application Role grants from #174. Delegations
// (#84) and tokens (#88-a) stay out until their routes exist.
import { useCallback, useEffect, useState } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Skeleton } from '../../ui/components/skeleton'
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
      <h2 id="admin-offboard-title" className="text-xl font-semibold tracking-tight">{t('admin.offboard')}</h2>
      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      {done && <Alert><AlertDescription role="status">{t('admin.offboardDone')}</AlertDescription></Alert>}

      <Card>
        <CardHeader>
          <CardTitle><h3 className="text-base font-semibold">{t('admin.tasks')}</h3></CardTitle>
        </CardHeader>
        <CardContent>
          {tasks === null && !error && (
            <div className="space-y-3">
              <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
              <Skeleton aria-hidden="true" className="h-10 w-full" />
            </div>
          )}
          {tasks?.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t('admin.noTasks')}</p>}
          {tasks && tasks.length > 0 && (
            <Table>
              <TableHeader><TableRow><TableHead>{t('admin.name')}</TableHead><TableHead>{t('admin.state')}</TableHead></TableRow></TableHeader>
              <TableBody>
                {tasks.map(task => (
                  <TableRow key={task.id}><TableCell className="font-medium">{task.name}</TableCell><TableCell>{task.state}</TableCell></TableRow>
                ))}
              </TableBody>
            </Table>
          )}
        </CardContent>
      </Card>

      <div className="grid gap-4 lg:grid-cols-2">
        <Card>
          <CardHeader>
            <CardTitle><h3 className="text-base font-semibold">{t('admin.membership')}</h3></CardTitle>
          </CardHeader>
          <CardContent className="space-y-2">
            {rows.filter(row => row.membership).map(row => (
              <div key={row.application.id} className="flex flex-wrap items-center justify-between gap-2 rounded-md border border-border px-3 py-2 text-sm">
                <span>{row.application.name}</span>
                <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(row.application)}>
                  {t('admin.revokeMembership')}
                </Button>
              </div>
            ))}
          </CardContent>
        </Card>

        <Card>
          <CardHeader>
            <CardTitle><h3 className="text-base font-semibold">{t('admin.rolesHeld')}</h3></CardTitle>
          </CardHeader>
          <CardContent className="space-y-2">
            {rows.map(row => row.roles.map(role => (
              <div key={`${row.application.id}:${role}`} className="flex flex-wrap items-center justify-between gap-2 rounded-md border border-border px-3 py-2 text-sm">
                <span>{row.application.name}: {role}</span>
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
        <CardHeader>
          <CardTitle><h3 className="text-base font-semibold">{t('admin.reassignTarget')}</h3></CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <UserGroupPicker items={directory.items} loading={directory.loading}
            error={directory.error ? t(directory.error) : null}
            onQueryChange={query => void directory.search(query)}
            onPick={item => {
              if (item.kind !== 'user') return
              setToUserId(item.id)
              setToUserName(item.displayName)
            }} />
          {toUserId && <p className="rounded-md bg-accent px-3 py-2 text-sm text-accent-foreground">{t('admin.picked').replace('{name}', toUserName)}</p>}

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
          <Button type="button" variant="outline" size="sm" onClick={() => setUserId(null)}>{t('admin.back')}</Button>
          <OffboardScreen userId={userId} />
        </div>
      ) : (
        <Card>
          <CardHeader>
            <CardTitle>
              <h2 id="admin-leaver-title" className="text-xl font-semibold tracking-tight">{t('admin.leaver')}</h2>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-4">
            <p className="text-sm text-muted-foreground">{t('admin.leaverHint')}</p>
            <UserGroupPicker items={directory.items} loading={directory.loading}
              error={directory.error ? t(directory.error) : null}
              onQueryChange={query => void directory.search(query)}
              onPick={item => { if (item.kind === 'user') setUserId(item.id) }} />
          </CardContent>
        </Card>
      )}
    </AdminGate>
  )
}
