// #215 / ADR-0035: the Admin area ships in the Runtime bundle. Applications, Membership
// and Application Role grants with a directory picker instead of raw GUIDs; every write
// goes through the /api/admin routes, each one Admin-only and audited server-side.
import { useCallback, useEffect, useState, type ReactNode } from 'react'
import {
  AppWindowIcon,
  ArrowLeftIcon,
  CheckIcon,
  DatabaseIcon,
  ExternalLinkIcon,
  FileTextIcon,
  KeyIcon,
  MailIcon,
  MinusIcon,
  PlusIcon,
  RocketIcon,
  ShieldAlertIcon,
  UsersIcon,
} from 'lucide-react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Badge } from '../../ui/components/badge'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { EmptyState, PageHeader } from '../../ui/components/page-header'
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
import { PluginsPage, type PluginRow } from './plugins/PluginsPage'
import { UserGroupPicker, type DirectoryItem } from './UserGroupPicker'
import { useDirectorySearch } from './useDirectorySearch'
import ReleasesScreen from './ReleasesScreen'
import { StorageSwitchList } from './StorageSwitchList'
import PartnersScreen from './PartnersScreen'
import PartnerUsersScreen from './PartnerUsersScreen'

type AdminApplication = { id: string; slug: string; name: string }
type Membership = {
  userId: string
  displayName?: string | null
  username?: string | null
  department?: string | null
  /** The key of the Workflow this Membership belongs to, when it is not a person's. */
  workflow?: string | null
  creator: boolean
  reviewer: boolean
}
type GroupMembership = { group: string; creator: boolean; reviewer: boolean }
type MembershipList = { memberships: Membership[]; groups: GroupMembership[] }
type RoleGrant = {
  granteeType: 'user' | 'group'
  grantee: string
  displayName?: string | null
  username?: string | null
  department?: string | null
  /** The key of the Workflow this grant belongs to, when it is not a person's. */
  workflow?: string | null
  self: boolean
}
type Role = {
  name: string
  permissions: { action: string; entity: string; field: string }[]
  grants: RoleGrant[]
}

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
  const [platformDomain, setPlatformDomain] = useState<string | null>(null)

  // Each Application lives on its own subdomain of the platform domain, on this same port.
  useEffect(() => {
    void (async () => {
      try {
        const response = await fetch('/bff/user', { credentials: 'same-origin' })
        const body: unknown = response.ok ? await response.json() : null
        if (typeof body === 'object' && body !== null && 'platformDomain' in body
          && typeof body.platformDomain === 'string') setPlatformDomain(body.platformDomain)
      } catch {
        // No platform domain: the Open application link is simply not offered.
      }
    })()
  }, [])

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
      <PageHeader
        headingId="admin-applications-title"
        eyebrow={t('admin.title')}
        title={t('studio.applications')}
        description={t('admin.description')}
        actions={(
          <nav aria-label={t('admin.title')} className="flex flex-wrap items-center gap-2">
            <Button asChild variant="outline" size="sm">
              <a href="/admin/offboard">
                <ShieldAlertIcon className="size-4" aria-hidden="true" />
                <span>{t('admin.offboard')}</span>
              </a>
            </Button>
            <Button asChild variant="outline" size="sm">
              <a href="/admin/audit">
                <FileTextIcon className="size-4" aria-hidden="true" />
                <span>{t('admin.audit')}</span>
              </a>
            </Button>
            <Button asChild variant="outline" size="sm">
              <a href="/admin/email-designer">
                <MailIcon className="size-4" aria-hidden="true" />
                <span>{t('admin.emailDesigner')}</span>
              </a>
            </Button>
            <Button asChild variant="outline" size="sm">
              <a href="/admin/partners">
                <UsersIcon className="size-4" aria-hidden="true" />
                <span>{t('partners.title')}</span>
              </a>
            </Button>
          </nav>
        )}
      />

      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="text-sm font-semibold">{t('admin.createApplication')}</CardTitle>
        </CardHeader>
        <CardContent className="pt-5">
          <form onSubmit={event => void create(event)} className="grid items-end gap-4 sm:grid-cols-[1fr_1fr_auto]">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.slug')}</span>
              <Input value={slug} onChange={event => setSlug(event.target.value)} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.name')}</span>
              <Input value={name} onChange={event => setName(event.target.value)} required />
            </label>
            <Button type="submit">
              <PlusIcon className="size-4" aria-hidden="true" />
              <span>{t('admin.create')}</span>
            </Button>
          </form>
        </CardContent>
      </Card>

      {applications === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
      {applications?.length === 0 && (
        <EmptyState
          icon={<AppWindowIcon className="size-6" aria-hidden="true" />}
          title={t('admin.noApplications')}
        />
      )}
      {applications && applications.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('admin.name')}</TableHead>
              <TableHead>{t('admin.slug')}</TableHead>
              <TableHead className="text-end" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {applications.map(application => (
              <TableRow key={application.id}>
                <TableCell className="font-semibold">{application.name}</TableCell>
                <TableCell className="font-mono text-xs text-muted-foreground">{application.slug}</TableCell>
                <TableCell className="text-end">
                  <div className="flex justify-end gap-2">
                    {platformDomain && (
                      <Button asChild size="sm">
                        <a href={`${window.location.protocol}//${encodeURIComponent(application.slug)}.${platformDomain}${window.location.port ? `:${window.location.port}` : ''}/runtime.html`}
                          target="_blank" rel="noopener noreferrer">
                          <ExternalLinkIcon className="size-4" aria-hidden="true" />
                          <span>{t('admin.openApplication')}</span>
                        </a>
                      </Button>
                    )}
                    <Button size="sm" variant="outline" type="button" onClick={() => onOpen(application)}>
                      {t('admin.chooseApplication')}
                    </Button>
                  </div>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

/** #319: the users, groups and Workflows an Application Role is granted to; the Admin's own grant says so. */
function RoleHolders({ role, onRevoke }: { role: Role; onRevoke: (grant: RoleGrant) => void }) {
  const { t } = useLocale()
  if (role.grants.length === 0)
    return <p className="mt-2 text-xs text-muted-foreground">{t('admin.roleNoHolders')}</p>
  return (
    <ul aria-label={t('admin.roleHolders').replace('{role}', () => role.name)}
      className="mt-2 divide-y divide-border border-t border-border">
      {role.grants.map(grant => (
        <li key={`${grant.granteeType}:${grant.grantee}`} className="flex flex-wrap items-center gap-2 py-2">
          {grant.granteeType === 'user' && !grant.displayName && !grant.workflow
            ? <span className="font-mono text-xs font-medium break-all">{grant.grantee}</span>
            : <span className="text-sm font-medium">{grant.displayName ?? grant.workflow ?? grant.grantee}</span>}
          {grant.displayName && (
            <span className="text-xs text-muted-foreground">
              {[grant.username, grant.department, grant.workflow !== grant.displayName && grant.workflow].filter(Boolean).join(' · ')}
            </span>
          )}
          {grant.granteeType === 'group' && <Badge variant="secondary">{t('admin.roleGroup')}</Badge>}
          {grant.workflow && <Badge variant="secondary">{t('admin.roleWorkflow')}</Badge>}
          {grant.self && <Badge variant="info">{t('admin.roleSelf')}</Badge>}
          {/* A Workflow's roles come from the Release, which would grant them again. */}
          {!grant.workflow && (
            <Button size="sm" variant="outline" type="button" className="ms-auto" onClick={() => onRevoke(grant)}
              aria-label={t('admin.revokeRoleFrom').replace('{role}', () => role.name)
                .replace('{name}', () => grant.displayName ?? grant.grantee)}>
              {t('admin.revoke')}
            </Button>
          )}
        </li>
      ))}
    </ul>
  )
}

function ApplicationAdminScreen({ slug, applicationId, onBack }:
  { slug: string; applicationId: string; onBack: () => void }) {
  const { t, locale } = useLocale()
  const directory = useDirectorySearch()
  const [picked, setPicked] = useState<DirectoryItem | null>(null)
  const [roleNotice, setRoleNotice] = useState<{ key: StringKey; role: string; name: string } | null>(null)
  const [creator, setCreator] = useState(false)
  const [reviewer, setReviewer] = useState(false)
  const [memberships, setMemberships] = useState<MembershipList | null>(null)
  const [roles, setRoles] = useState<Role[] | null>(null)
  const [plugins, setPlugins] = useState<PluginRow[] | null>(null)
  const [error, setError] = useState<StringKey | null>(null)
  const [setupStarted, setSetupStarted] = useState<{ userId: string; expiresAt: string } | null>(null)
  const [totpBusy, setTotpBusy] = useState<string | null>(null)
  const [activation, setActivation] = useState<{ userId: string; name: string } | null>(null)
  const [activationCode, setActivationCode] = useState('')
  const [activationBusy, setActivationBusy] = useState(false)
  const [activationError, setActivationError] = useState<StringKey | null>(null)
  const [activationDone, setActivationDone] = useState(false)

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

  const loadPlugins = useCallback(async () => {
    try {
      const response = await fetch(`/api/admin/applications/${encodeURIComponent(applicationId)}/plugins`,
        { credentials: 'same-origin' })
      if (!response.ok) { setError('admin.loadFailed'); return }
      const body = await response.json() as { plugins: PluginRow[] }
      setPlugins(body.plugins)
    } catch {
      setError('admin.loadFailed')
    }
  }, [applicationId])

  useEffect(() => {
    setError(null)
    void loadMemberships()
    void loadRoles()
    void loadPlugins()
  }, [loadMemberships, loadRoles, loadPlugins])

  const togglePlugin = async (pluginId: string, enabled: boolean) => {
    setError(null)
    try {
      const response = await adminWrite('PUT',
        `/api/admin/applications/${encodeURIComponent(applicationId)}/plugins/${encodeURIComponent(pluginId)}`,
        { enabled })
      if (!response.ok) { setError('admin.actionFailed'); return }
      await loadPlugins()
    } catch {
      setError('admin.actionFailed')
    }
  }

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

  const openActivation = (userId: string, name: string) => {
    setActivation({ userId, name })
    setActivationCode('')
    setActivationError(null)
    setActivationDone(false)
  }

  const startTotp = async (userId: string) => {
    setError(null)
    setTotpBusy(userId)
    try {
      const response = await adminWrite('POST',
        `/api/admin/applications/${encodeURIComponent(applicationId)}/users/${encodeURIComponent(userId)}/totp/enroll`)
      if (!response.ok) {
        setError('admin.totpStartFailed')
        setSetupStarted(null)
        return
      }
      const body = await response.json().catch(() => null) as
        { revision?: number; expiresAt?: string } | null
      if (!body?.expiresAt) {
        setError('admin.totpStartFailed')
        setSetupStarted(null)
        return
      }
      setSetupStarted({ userId, expiresAt: body.expiresAt })
      const name = memberships?.memberships.find((member) => member.userId === userId)?.displayName
        ?? userId
      openActivation(userId, name)
    } catch {
      setError('admin.totpStartFailed')
      setSetupStarted(null)
    } finally {
      setTotpBusy(null)
    }
  }

  const activateTotp = async () => {
    if (!activation || activationBusy || !activationCode.trim()) return
    setActivationBusy(true)
    setActivationError(null)
    setActivationDone(false)
    try {
      const response = await adminWrite('POST',
        `/api/admin/applications/${encodeURIComponent(applicationId)}/users/${encodeURIComponent(activation.userId)}/totp/activate`,
        { code: activationCode.trim() })
      if (!response.ok) {
        setActivationError('admin.totpActivateFailed')
        return
      }
      setActivationCode('')
      setActivationDone(true)
    } catch {
      setActivationError('admin.totpActivateFailed')
    } finally {
      setActivationBusy(false)
    }
  }

  const changeRole = async (role: string, grant: boolean, holder = picked) => {
    if (!holder) return
    setError(null)
    setRoleNotice(null)
    const url = `/api/admin/applications/${encodeURIComponent(slug)}/roles/${encodeURIComponent(role)}`
      + `/grants/${holder.kind}/${encodeURIComponent(holder.id)}`
    try {
      const response = await adminWrite(grant ? 'PUT' : 'DELETE', url)
      if (!response.ok) { setError('admin.grantFailed'); return }
      setRoleNotice({ key: grant ? 'admin.roleGranted' : 'admin.roleRevoked', role, name: holder.displayName })
      await loadRoles()
    } catch {
      setError('admin.grantFailed')
    }
  }

  return (
    <section aria-labelledby="admin-application-title" className="space-y-6">
      <PageHeader
        headingId="admin-application-title"
        eyebrow={t('admin.title')}
        title={slug}
        actions={(
          <div className="flex flex-wrap items-center gap-2">
            <Button type="button" variant="outline" size="sm" onClick={onBack}>
              <ArrowLeftIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
              <span>{t('admin.back')}</span>
            </Button>
            <Button asChild variant="outline" size="sm">
              <a href={`/admin/applications/${encodeURIComponent(slug)}/releases`}>
                <RocketIcon className="size-4" aria-hidden="true" />
                <span>{t('admin.releases')}</span>
              </a>
            </Button>
            <Button asChild variant="outline" size="sm">
              <a href={`/admin/applications/${encodeURIComponent(applicationId)}/data-sources`}>
                <DatabaseIcon className="size-4" aria-hidden="true" />
                <span>{t('admin.dataSources')}</span>
              </a>
            </Button>
          </div>
        )}
      />

      {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle><h3 className="text-base font-semibold">{t('admin.grantee')}</h3></CardTitle>
        </CardHeader>
        <CardContent className="space-y-4 pt-5">
          <UserGroupPicker items={directory.items} loading={directory.loading}
            error={directory.error ? t(directory.error) : null}
            onQueryChange={query => void directory.search(query)}
            onPick={item => setPicked(item)} />
          {picked && (
            <p className="rounded-lg border border-[var(--primary-border)] bg-[var(--primary-soft)] px-3 py-2 text-sm font-medium text-primary">
              {t('admin.picked').replace('{name}', picked.displayName)}
            </p>
          )}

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

      <div className="space-y-4">
        <h3 className="text-base font-semibold">{t('admin.memberships')}</h3>
        {memberships === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
        {memberships && memberships.memberships.length === 0 && memberships.groups.length === 0 && (
          <EmptyState
            icon={<UsersIcon className="size-6" aria-hidden="true" />}
            title={t('admin.membershipsEmpty')}
          />
        )}
        {memberships && memberships.memberships.length > 0 && (
          <Table>
            <TableHeader><TableRow><TableHead>{t('admin.membershipUsers')}</TableHead><TableHead>{t('admin.creator')}</TableHead><TableHead>{t('admin.reviewer')}</TableHead><TableHead className="text-end" /></TableRow></TableHeader>
            <TableBody>
              {memberships.memberships.map(membership => (
                <TableRow key={membership.userId}>
                  <TableCell>
                    {membership.displayName || membership.workflow ? (
                      <>
                        <span className="flex flex-wrap items-center gap-2 text-sm font-semibold">
                          {membership.displayName ?? membership.workflow}
                          {membership.workflow && <Badge variant="secondary">{t('admin.roleWorkflow')}</Badge>}
                        </span>
                        <span className="block text-xs text-muted-foreground">
                          {[membership.username, membership.department, membership.displayName && membership.workflow].filter(Boolean).join(' · ')}
                        </span>
                      </>
                    ) : <span className="font-mono text-xs font-medium">{membership.userId}</span>}
                  </TableCell>
                  <TableCell>
                    {membership.creator
                      ? <Badge variant="success"><CheckIcon className="size-3" aria-hidden="true" /></Badge>
                      : <MinusIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
                  </TableCell>
                  <TableCell>
                    {membership.reviewer
                      ? <Badge variant="success"><CheckIcon className="size-3" aria-hidden="true" /></Badge>
                      : <MinusIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
                  </TableCell>
                  <TableCell className="text-end space-x-2 rtl:space-x-reverse">
                    <Button size="sm" type="button" variant={picked?.id === membership.userId ? 'default' : 'outline'}
                      onClick={() => setPicked({
                        kind: 'user',
                        id: membership.userId,
                        displayName: membership.displayName ?? membership.workflow ?? membership.userId,
                      })}>
                      {t('admin.manageRoles')}
                    </Button>
                    <Button size="sm" variant="outline" type="button"
                      loading={totpBusy === membership.userId}
                      disabled={totpBusy !== null}
                      onClick={() => void startTotp(membership.userId)}>
                      {t('admin.totpEnroll')}
                    </Button>
                    <Button size="sm" variant="outline" type="button"
                      onClick={() => openActivation(membership.userId,
                        membership.displayName ?? membership.userId)}>
                      {t('admin.totpActivateOpen')}
                    </Button>
                    <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(
                      `/api/admin/applications/${encodeURIComponent(slug)}/memberships/${encodeURIComponent(membership.userId)}`)}>
                      {t('admin.revoke')}
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
        {memberships && memberships.groups.length > 0 && (
          <Table>
            <TableHeader><TableRow><TableHead>{t('admin.membershipGroups')}</TableHead><TableHead>{t('admin.creator')}</TableHead><TableHead>{t('admin.reviewer')}</TableHead><TableHead className="text-end" /></TableRow></TableHeader>
            <TableBody>
              {memberships.groups.map(membership => (
                <TableRow key={membership.group}>
                  <TableCell className="font-medium">{membership.group}</TableCell>
                  <TableCell>
                    {membership.creator
                      ? <Badge variant="success"><CheckIcon className="size-3" aria-hidden="true" /></Badge>
                      : <MinusIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
                  </TableCell>
                  <TableCell>
                    {membership.reviewer
                      ? <Badge variant="success"><CheckIcon className="size-3" aria-hidden="true" /></Badge>
                      : <MinusIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
                  </TableCell>
                  <TableCell className="text-end">
                    <Button size="sm" variant="outline" type="button" onClick={() => void revokeMembership(
                      `/api/admin/applications/${encodeURIComponent(slug)}/memberships/groups/${encodeURIComponent(membership.group)}`)}>
                      {t('admin.revoke')}
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </div>

      {setupStarted && (
        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle>
              <h3 className="text-base font-semibold">{t('admin.totpSetupSentHeading')}</h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-3 pt-5">
            <p className="text-sm text-muted-foreground">{t('admin.totpSetupSentHelp')}</p>
            <p role="status" className="text-sm">
              <span className="font-medium">{t('admin.totpSetupExpires')}: </span>
              <span>{formatDate(locale, setupStarted.expiresAt)}</span>
            </p>
          </CardContent>
        </Card>
      )}

      {activation && (
        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle>
              <h3 className="text-base font-semibold">
                {t('admin.totpActivateHeading')} · {activation.name}
              </h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-3 pt-5">
            {activationError && (
              <Alert variant="destructive"><AlertDescription>{t(activationError)}</AlertDescription></Alert>
            )}
            {activationDone && (
              <Alert variant="success">
                <AlertDescription role="status">{t('admin.totpActivated')}</AlertDescription>
              </Alert>
            )}
            <p className="text-sm text-muted-foreground">{t('admin.totpActivateHelp')}</p>
            <label htmlFor="admin-totp-activation-code" className="block text-sm font-medium">
              {t('admin.totpActivateCode')}
            </label>
            <div className="flex flex-wrap items-center gap-2">
              <Input id="admin-totp-activation-code" value={activationCode} autoComplete="off"
                onChange={(event) => setActivationCode(event.target.value)} className="min-w-0 flex-1 font-mono" />
              <Button type="button" loading={activationBusy} disabled={!activationCode.trim()}
                onClick={() => void activateTotp()}>
                {t('admin.totpActivate')}
              </Button>
            </div>
          </CardContent>
        </Card>
      )}

      <InstancesScreen applicationId={applicationId} />

      <StorageSwitchList applicationId={applicationId} />

      {plugins !== null && (
        <PluginsPage applicationId={applicationId} plugins={plugins} onToggle={togglePlugin} />
      )}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="flex items-center gap-2">
            <KeyIcon className="size-4 text-primary" aria-hidden="true" />
            <h3 className="text-base font-semibold">{t('admin.roles')}</h3>
          </CardTitle>
        </CardHeader>
        <CardContent className="pt-5">
          <p className="mb-3 text-sm text-muted-foreground">
            {picked
              ? t('admin.rolesFor').replace('{name}', picked.displayName)
              : t('admin.rolesPickFirst')}
          </p>
          <div role="status" aria-live="polite">
            {roleNotice && (
              <Alert variant="success" className="mb-3">
                <AlertDescription>
                  {t(roleNotice.key).replace('{role}', () => roleNotice.role).replace('{name}', () => roleNotice.name)}
                </AlertDescription>
              </Alert>
            )}
          </div>
          {roles === null && !error && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
          {roles?.length === 0 && (
            <EmptyState
              icon={<KeyIcon className="size-6" aria-hidden="true" />}
              title={t('admin.noRoles')}
            />
          )}
          {roles && roles.length > 0 && (
            <ul className="space-y-2">
              {roles.map(role => (
                <li key={role.name} className="rounded-lg border border-border bg-muted/30 px-3.5 py-2.5">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <span className="text-sm font-semibold">{role.name}</span>
                    <div className="flex gap-2">
                      <Button size="sm" type="button" disabled={!picked} onClick={() => void changeRole(role.name, true)}>
                        {t('admin.grantRole')}
                      </Button>
                      <Button size="sm" variant="outline" type="button" disabled={!picked} onClick={() => void changeRole(role.name, false)}>
                        {t('admin.revokeRole')}
                      </Button>
                    </div>
                  </div>
                  <RoleHolders role={role} onRevoke={grant => void changeRole(role.name, false, {
                    kind: grant.granteeType,
                    id: grant.grantee,
                    displayName: grant.displayName ?? grant.grantee,
                  })} />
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
      <p>
        <a
          className="inline-flex min-h-9 items-center gap-1.5 text-sm font-medium text-primary underline-offset-4 hover:underline"
          href="/admin/partners"
        >
          <ArrowLeftIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
          <span>{t('partnerUsers.back')}</span>
        </a>
      </p>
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
