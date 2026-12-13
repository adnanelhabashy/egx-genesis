// #215 (ADR-0035): offboarding inside the Runtime bundle. The leaver's open tasks come from
// #177's admin task routes; Membership and Application Role grants from #174. Delegations
// (#84) and tokens (#88-a) stay out until their routes exist.
import { useCallback, useEffect, useState } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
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
    <section aria-labelledby="admin-offboard-title">
      <h2 id="admin-offboard-title">{t('admin.offboard')}</h2>
      {error && <p role="alert">{t(error)}</p>}
      {done && <p role="status">{t('admin.offboardDone')}</p>}

      <h3>{t('admin.tasks')}</h3>
      {tasks === null && !error && <p role="status">{t('common.loading')}</p>}
      {tasks?.length === 0 && <p>{t('admin.noTasks')}</p>}
      {tasks && tasks.length > 0 && (
        <table>
          <thead><tr><th>{t('admin.name')}</th><th>{t('admin.state')}</th></tr></thead>
          <tbody>
            {tasks.map(task => (
              <tr key={task.id}><td>{task.name}</td><td>{task.state}</td></tr>
            ))}
          </tbody>
        </table>
      )}

      <h3>{t('admin.membership')}</h3>
      {rows.filter(row => row.membership).map(row => (
        <p key={row.application.id}>
          {row.application.name}{' '}
          <button type="button" onClick={() => void revokeMembership(row.application)}>
            {t('admin.revokeMembership')}
          </button>
        </p>
      ))}

      <h3>{t('admin.rolesHeld')}</h3>
      {rows.map(row => row.roles.map(role => (
        <p key={`${row.application.id}:${role}`}>
          {row.application.name}: {role}{' '}
          <button type="button" disabled={revokedRoles.includes(`${row.application.id}:${role}`)}
            onClick={() => void revokeRole(row.application, role)}>
            {t('admin.revokeRole')}
          </button>
        </p>
      )))}

      <h3>{t('admin.reassignTarget')}</h3>
      <UserGroupPicker items={directory.items} loading={directory.loading}
        error={directory.error ? t(directory.error) : null}
        onQueryChange={query => void directory.search(query)}
        onPick={item => {
          if (item.kind !== 'user') return
          setToUserId(item.id)
          setToUserName(item.displayName)
        }} />
      {toUserId && <p>{t('admin.picked').replace('{name}', toUserName)}</p>}

      <label>{t('admin.reason')}
        <textarea value={reason} onChange={event => setReason(event.target.value)} />
      </label>
      <p>
        <button type="button" disabled={!reason.trim() || !toUserId || (tasks?.length ?? 0) === 0}
          onClick={() => void reassignAll()}>
          {t('admin.reassignOpen')}
        </button>{' '}
        <button type="button" disabled={!reason.trim() || (tasks?.length ?? 0) === 0}
          onClick={() => void forceReleaseAll()}>
          {t('admin.forceRelease')}
        </button>
      </p>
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
        <>
          <button type="button" onClick={() => setUserId(null)}>{t('admin.back')}</button>
          <OffboardScreen userId={userId} />
        </>
      ) : (
        <section aria-labelledby="admin-leaver-title">
          <h2 id="admin-leaver-title">{t('admin.leaver')}</h2>
          <p>{t('admin.leaverHint')}</p>
          <UserGroupPicker items={directory.items} loading={directory.loading}
            error={directory.error ? t(directory.error) : null}
            onQueryChange={query => void directory.search(query)}
            onPick={item => { if (item.kind === 'user') setUserId(item.id) }} />
        </section>
      )}
    </AdminGate>
  )
}
