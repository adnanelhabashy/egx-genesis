// #215 / ADR-0035: the Admin area ships in the Runtime bundle. Applications, Membership
// and Application Role grants with a directory picker instead of raw GUIDs; every write
// goes through the /api/admin routes, each one Admin-only and audited server-side.
import { useCallback, useEffect, useState, type ReactNode } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'
import { adminWrite } from './adminApi'
import { InstancesScreen } from './InstancesScreen'
import { UserGroupPicker, type DirectoryItem } from './UserGroupPicker'
import { useDirectorySearch } from './useDirectorySearch'
import ReleasesScreen from './ReleasesScreen'
import PartnersScreen from './PartnersScreen'
import PartnerUsersScreen from './PartnerUsersScreen'

type AdminApplication = { id: string; slug: string; name: string }
type Membership = { userId: string; creator: boolean; reviewer: boolean }
type GroupMembership = { group: string; creator: boolean; reviewer: boolean }
type MembershipList = { memberships: Membership[]; groups: GroupMembership[] }
type Role = { name: string; permissions: { action: string; entity: string; field: string }[] }

export type AdminAppProps = Record<string, never>

/** The Admin nav and pages exist only for the egx-admins directory group (ADR-0015); the
 * server still refuses every route to anyone else. */
export function AdminGate({ children }: { children: ReactNode }) {
  const { t } = useLocale()
  const [isAdmin, setIsAdmin] = useState<boolean | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/bff/user', { credentials: 'same-origin' })
        const body: unknown = response.ok ? await response.json() : null
        const groups = typeof body === 'object' && body !== null && 'groups' in body && Array.isArray(body.groups)
          ? body.groups as unknown[]
          : []
        if (active) setIsAdmin(groups.includes('egx-admins'))
      } catch {
        if (active) setIsAdmin(false)
      }
    })()
    return () => { active = false }
  }, [])

  if (isAdmin === null) return <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
  if (!isAdmin) return <Alert variant="destructive"><AlertDescription>{t('admin.noPermission')}</AlertDescription></Alert>
  return <>{children}</>
}

function ApplicationsTable({ onOpen }: { onOpen: (application: AdminApplication) => void }) {
  const { t } = useLocale()
  const [applications, setApplications] = useState<AdminApplication[] | null>(null)
  const [error, setError] = useState<StringKey | null>(null)
  const [slug, setSlug] = useState('')
  const [name, setName] = useState('')

  const load = async () => {
    try {
      const response = await fetch('/api/admin/applications', { credentials: 'same-origin' })
      if (!response.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { items: AdminApplication[] }
      setError(null)
      setApplications(body.items)
    } catch {
      setError('admin.loadFailed')
    }
  }

  useEffect(() => { void load() }, [])

  const create = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    setError(null)
    try {
      const response = await adminWrite('POST', '/api/admin/applications', { slug, name })
      if (response.status === 409) { setError('admin.slugTaken'); return }
      if (response.status === 502) { setError('admin.keycloakUnavailable'); return }
      if (!response.ok) { setError('admin.createFailed'); return }
      setSlug('')
      setName('')
      await load()
    } catch {
      setError('admin.createFailed')
    }
  }

  return (
    <section aria-labelledby="admin-applications-title" className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-4">
        <h2 id="admin-applications-title" className="text-xl font-semibold tracking-tight">{t('studio.applications')}</h2>
        <nav aria-label={t('admin.title')} className="flex flex-wrap gap-4 text-sm font-medium text-primary">
          <a className="inline-flex min-h-9 items-center underline-offset-4 hover:underline" href="/admin/offboard">{t('admin.offboard')}</a>
          <a className="inline-flex min-h-9 items-center underline-offset-4 hover:underline" href="/admin/audit">{t('admin.audit')}</a>
          <a className="inline-flex min-h-9 items-center underline-offset-4 hover:underline" href="/admin/partners">{t('partners.title')}</a>
        </nav>
      </div>
      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      <Card>
        <CardContent className="pt-6">
          <form onSubmit={event => void create(event)} className="grid items-end gap-4 sm:grid-cols-[1fr_1fr_auto]">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.slug')}</span>
              <Input value={slug} onChange={event => setSlug(event.target.value)} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.name')}</span>
              <Input value={name} onChange={event => setName(event.target.value)} required />
            </label>
            <Button type="submit">{t('admin.create')}</Button>
          </form>
        </CardContent>
      </Card>
      {applications === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
      {applications?.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t('admin.noApplications')}</p>}
      {applications && applications.length > 0 && (
        <Card>
          <CardHeader>
            <CardTitle className="sr-only">{t('studio.applications')}</CardTitle>
          </CardHeader>
          <CardContent>
            <Table>
              <TableHeader>
                <TableRow><TableHead>{t('admin.name')}</TableHead><TableHead>{t('admin.slug')}</TableHead><TableHead /></TableRow>
              </TableHeader>
              <TableBody>
                {applications.map(application => (
                  <TableRow key={application.id}>
                    <TableCell className="font-medium">{application.name}</TableCell>
                    <TableCell>{application.slug}</TableCell>
                    <TableCell><Button size="sm" variant="outline" type="button" onClick={() => onOpen(application)}>{t('admin.chooseApplication')}</Button></TableCell>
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

function ApplicationAdminScreen({ slug, applicationId, onBack }:
  { slug: string; applicationId: string; onBack: () => void }) {
  const { t } = useLocale()
  const directory = useDirectorySearch()
  const [picked, setPicked] = useState<DirectoryItem | null>(null)
  const [creator, setCreator] = useState(false)
  const [reviewer, setReviewer] = useState(false)
  const [memberships, setMemberships] = useState<MembershipList | null>(null)
  const [roles, setRoles] = useState<Role[] | null>(null)
  const [error, setError] = useState<StringKey | null>(null)

  const loadMemberships = useCallback(async () => {
    try {
      const response = await fetch(`/api/admin/applications/${encodeURIComponent(slug)}/memberships`,
        { credentials: 'same-origin' })
      if (!response.ok) { setError('admin.loadFailed'); return }
      setMemberships(await response.json() as MembershipList)
    } catch {
      setError('admin.loadFailed')
    }
  }, [slug])

  const loadRoles = useCallback(async () => {
    try {
      const response = await fetch(`/api/admin/applications/${encodeURIComponent(slug)}/roles`,
        { credentials: 'same-origin' })
      if (!response.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { roles: Role[] }
      setRoles(body.roles)
    } catch {
      setError('admin.loadFailed')
    }
  }, [slug])

  useEffect(() => {
    setError(null)
    void loadMemberships()
    void loadRoles()
  }, [loadMemberships, loadRoles])

  const grantMembership = async () => {
    if (!picked) return
    setError(null)
    const url = picked.kind === 'user'
      ? `/api/admin/applications/${encodeURIComponent(slug)}/memberships/${encodeURIComponent(picked.id)}`
      : `/api/admin/applications/${encodeURIComponent(slug)}/memberships/groups/${encodeURIComponent(picked.id)}`
    try {
      const response = await adminWrite('PUT', url, { creator, reviewer })
      if (!response.ok) { setError('admin.grantFailed'); return }
      await loadMemberships()
    } catch {
      setError('admin.grantFailed')
    }
  }

  const revokeMembership = async (url: string) => {
    setError(null)
    try {
      const response = await adminWrite('DELETE', url)
      if (!response.ok) { setError('admin.grantFailed'); return }
      await loadMemberships()
    } catch {
      setError('admin.grantFailed')
    }
  }

  const changeRole = async (role: string, grant: boolean) => {
    if (!picked) return
    setError(null)
    const url = `/api/admin/applications/${encodeURIComponent(slug)}/roles/${encodeURIComponent(role)}`
      + `/grants/${picked.kind}/${encodeURIComponent(picked.id)}`
    try {
      const response = await adminWrite(grant ? 'PUT' : 'DELETE', url)
      if (!response.ok) setError('admin.grantFailed')
    } catch {
      setError('admin.grantFailed')
    }
  }

  return (
    <section aria-labelledby="admin-application-title" className="space-y-6">
      <div className="flex flex-wrap items-center gap-4">
        <Button type="button" variant="outline" size="sm" onClick={onBack}>{t('admin.back')}</Button>
        <h2 id="admin-application-title" className="text-xl font-semibold tracking-tight">{slug}</h2>
      </div>
      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
      <div className="flex flex-wrap gap-4 text-sm font-medium text-primary">
        <a className="inline-flex min-h-9 items-center underline-offset-4 hover:underline" href={`/admin/applications/${encodeURIComponent(slug)}/releases`}>{t('admin.releases')}</a>
        <a className="inline-flex min-h-9 items-center underline-offset-4 hover:underline" href={`/admin/applications/${encodeURIComponent(applicationId)}/data-sources`}>{t('admin.dataSources')}</a>
      </div>

      <Card>
        <CardHeader>
          <CardTitle><h3 className="text-base font-semibold">{t('admin.grantee')}</h3></CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          <UserGroupPicker items={directory.items} loading={directory.loading}
            error={directory.error ? t(directory.error) : null}
            onQueryChange={query => void directory.search(query)}
            onPick={item => setPicked(item)} />
          {picked && <p className="rounded-md bg-accent px-3 py-2 text-sm text-accent-foreground">{t('admin.picked').replace('{name}', picked.displayName)}</p>}

          <div className="flex flex-wrap items-center gap-4 border-t border-border pt-4">
            <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium">
              <input type="checkbox" className="size-4 accent-primary" checked={creator} onChange={event => setCreator(event.target.checked)} /> {t('admin.creator')}
            </label>
            <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium">
              <input type="checkbox" className="size-4 accent-primary" checked={reviewer} onChange={event => setReviewer(event.target.checked)} /> {t('admin.reviewer')}
            </label>
            <Button type="button" disabled={!picked} onClick={() => void grantMembership()}>{t('admin.grant')}</Button>
          </div>
        </CardContent>
      </Card>

      <h3 className="text-base font-semibold">{t('admin.memberships')}</h3>
      {memberships === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
      {memberships && memberships.memberships.length === 0 && memberships.groups.length === 0
        && <p className="py-4 text-center text-sm text-muted-foreground">{t('admin.membershipsEmpty')}</p>}
      {memberships && memberships.memberships.length > 0 && (
        <Card>
          <CardContent className="pt-6">
            <Table>
              <TableHeader><TableRow><TableHead>{t('admin.membershipUsers')}</TableHead><TableHead>{t('admin.creator')}</TableHead><TableHead>{t('admin.reviewer')}</TableHead><TableHead /></TableRow></TableHeader>
              <TableBody>
                {memberships.memberships.map(membership => (
                  <TableRow key={membership.userId}>
                    <TableCell className="font-medium">{membership.userId}</TableCell>
                    <TableCell>{membership.creator ? '✓' : '—'}</TableCell>
                    <TableCell>{membership.reviewer ? '✓' : '—'}</TableCell>
                    <TableCell>
                      <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(
                        `/api/admin/applications/${encodeURIComponent(slug)}/memberships/${encodeURIComponent(membership.userId)}`)}>
                        {t('admin.revoke')}
                      </Button>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      )}
      {memberships && memberships.groups.length > 0 && (
        <Card>
          <CardContent className="pt-6">
            <Table>
              <TableHeader><TableRow><TableHead>{t('admin.membershipGroups')}</TableHead><TableHead>{t('admin.creator')}</TableHead><TableHead>{t('admin.reviewer')}</TableHead><TableHead /></TableRow></TableHeader>
              <TableBody>
                {memberships.groups.map(membership => (
                  <TableRow key={membership.group}>
                    <TableCell className="font-medium">{membership.group}</TableCell>
                    <TableCell>{membership.creator ? '✓' : '—'}</TableCell>
                    <TableCell>{membership.reviewer ? '✓' : '—'}</TableCell>
                    <TableCell>
                      <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(
                        `/api/admin/applications/${encodeURIComponent(slug)}/memberships/groups/${encodeURIComponent(membership.group)}`)}>
                        {t('admin.revoke')}
                      </Button>
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      )}

      <InstancesScreen applicationId={applicationId} />

      <Card>
        <CardHeader>
          <CardTitle><h3 className="text-base font-semibold">{t('admin.roles')}</h3></CardTitle>
        </CardHeader>
        <CardContent>
          {roles === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
          {roles?.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t('admin.noRoles')}</p>}
          {roles && roles.length > 0 && (
            <ul className="space-y-2">
              {roles.map(role => (
                <li key={role.name} className="flex flex-wrap items-center justify-between gap-2 rounded-md border border-border px-3 py-2">
                  <span className="text-sm font-medium">{role.name}</span>
                  <div className="flex gap-2">
                    <Button size="sm" type="button" disabled={!picked} onClick={() => void changeRole(role.name, true)}>
                      {t('admin.grantRole')}
                    </Button>
                    <Button size="sm" variant="outline" type="button" disabled={!picked} onClick={() => void changeRole(role.name, false)}>
                      {t('admin.revokeRole')}
                    </Button>
                  </div>
                </li>
              ))}
            </ul>
          )}
        </CardContent>
      </Card>
    </section>
  )
}

/**
 * /admin/applications/{slug}/releases (#217): the Releases screen. A Reviewer or an Admin may
 * roll back; the host table inside it is Admin-only, and the server refuses both otherwise —
 * so the shell only says who may press the button.
 */
export function AdminReleases({ slug }: { slug: string }) {
  const [canRollback, setCanRollback] = useState(false)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/design/applications', { credentials: 'same-origin' })
        if (!response.ok) return
        const body = await response.json() as { applications: { slug: string; roles: string[] }[] }
        const roles = body.applications.find(application => application.slug === slug)?.roles ?? []
        if (active) setCanRollback(roles.includes('reviewer') || roles.includes('admin'))
      } catch {
        // The screen answers for itself: the server refuses a Rollback it does not allow.
      }
    })()
    return () => { active = false }
  }, [slug])

  return <ReleasesScreen applicationSlug={slug} canRollback={canRollback} />
}

/** /admin/partners (#243): only the egx-admins group (ADR-0015) administers Partners. */
export function AdminPartners() {
  const { t } = useLocale()
  const [isAdmin, setIsAdmin] = useState<boolean | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/bff/user', { credentials: 'same-origin' })
        const body: unknown = response.ok ? await response.json() : null
        const groups = typeof body === 'object' && body !== null && 'groups' in body && Array.isArray(body.groups)
          ? body.groups as unknown[]
          : []
        if (active) setIsAdmin(groups.includes('egx-admins'))
      } catch {
        if (active) setIsAdmin(false)
      }
    })()
    return () => { active = false }
  }, [])

  if (isAdmin === null) return <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
  return <PartnersScreen canAdminister={isAdmin} />
}

/** /admin/partners/{partnerId} (#243): Partner Administrators are not in the Keycloak groups
 * claim, so any signed-in user reaches the screen and the API's 403 decides access. */
export function AdminPartnerUsers({ partnerId }: { partnerId: string }) {
  const { t } = useLocale()
  const [signedIn, setSignedIn] = useState<boolean | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/bff/user', { credentials: 'same-origin' })
        if (active) setSignedIn(response.ok)
      } catch {
        if (active) setSignedIn(false)
      }
    })()
    return () => { active = false }
  }, [])

  if (signedIn === null) return <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
  return (
    <div className="space-y-4">
      <p><a className="inline-flex min-h-9 items-center text-sm font-medium text-primary underline-offset-4 hover:underline" href="/admin/partners">{t('partnerUsers.back')}</a></p>
      <PartnerUsersScreen partnerId={partnerId} canAdminister={signedIn} />
    </div>
  )
}

export default function AdminApp(_props: AdminAppProps) {
  const [application, setApplication] = useState<AdminApplication | null>(null)
  return (
    <AdminGate>
      {application
        ? <ApplicationAdminScreen slug={application.slug} applicationId={application.id}
            onBack={() => setApplication(null)} />
        : <ApplicationsTable onOpen={setApplication} />}
    </AdminGate>
  )
}
