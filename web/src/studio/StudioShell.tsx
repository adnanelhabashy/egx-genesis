import { useEffect, useMemo, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import {
  AppWindowIcon,
  CheckCircle2Icon,
  CheckSquareIcon,
  ClockIcon,
  DatabaseIcon,
  FileCodeIcon,
  FileTextIcon,
  LayoutTemplateIcon,
  LayersIcon,
  LockIcon,
  MenuIcon,
  PaletteIcon,
  PlayCircleIcon,
  PlusCircleIcon,
  PlusIcon,
  SearchIcon,
  ShieldCheckIcon,
  SparklesIcon,
  Trash2Icon,
  UsersIcon,
  WebhookIcon,
  WorkflowIcon,
} from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import AppShell from '../ui/AppShell'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'
import { Input } from '../ui/components/input'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { cn } from '../ui/lib/utils'
import '../reporting/telerik-theme.css'
import DataModelDesigner from './DataModelDesigner'
import { DeleteDraftDialog } from './DeleteDraftDialog'
import { EntryPointEditor } from './EntryPointEditor'
import JsonDefinitionEditor from './JsonDefinitionEditor'
import { MenuEditor } from './MenuEditor'
import NewDefinition from './NewDefinition'
import { PageDefinitionEditor } from './PageEditor'
import ReportDesignerFrame from './ReportDesignerFrame'
import ReportsPage from './ReportsPage'
import ReviewScreen from './ReviewScreen'
import { RolePermissionsEditor } from './RolePermissionsEditor'
import StudioApp from './StudioApp'
import { ThemeDefinitionEditor } from './ThemeEditor'

export interface StudioShellProps {
  initialSlug?: string
}

interface ApplicationEntry {
  id: string
  slug: string
  name: string
  roles: string[]
  apiMajor?: number
  hasActiveRelease?: boolean
}

interface DefinitionEntry {
  kind: string
  key: string
  draftRevision: number
  activeVersion: number | null
  differsFromActive: boolean
}

interface Route {
  slug?: string
  kind?: string
  key?: string
  screen?: 'review' | 'reports'
}

type Notice = { key: StringKey; detail?: string; variant?: 'destructive' | 'success' }

const definitionKinds = [
  'Form', 'DataModel', 'Workflow', 'RolePermissions', 'Rule', 'EntryPoint', 'Endpoint',
  'Grid', 'ReportingView', 'Page', 'Dashboard', 'Theme', 'Layout', 'Menu', 'DataOperation', 'Report',
  'Lookup',
]

function normalizeKind(kind: string): string {
  return definitionKinds.find((known) => known.toLowerCase() === kind.toLowerCase()) ?? kind
}

// A signed-out Studio has nothing to show: send the person to sign in, then back here.
function signIn() {
  location.href = `/bff/login?returnUrl=${encodeURIComponent(location.pathname + location.search)}`
}

function readRoute(pathname: string, initialSlug?: string): Route {
  const search = new URLSearchParams(location.search)
  if (pathname === '/review' || pathname === '/review.html')
    return { slug: search.get('application') ?? initialSlug, screen: 'review' }
  if (search.get('screen') === 'data-model')
    return { slug: initialSlug, kind: 'DataModel', key: search.get('entity') ?? '' }
  if (pathname === '/studio/reports' || (pathname.startsWith('/studio/') && pathname.endsWith('/reports')))
    return { slug: pathname.split('/')[2] ?? search.get('application') ?? initialSlug, screen: 'reports' }
  if (pathname === '/studio.html' || pathname === '/studio') return { slug: initialSlug }
  const path = pathname.startsWith('/studio/') ? pathname.slice('/studio'.length) : pathname
  const [slug, kind, ...rest] = path.split('/').filter(Boolean).map(decodeURIComponent)
  return slug ? { slug, kind: kind ? normalizeKind(kind) : undefined, key: rest.join('/') } : { slug: initialSlug }
}

/** The Elsa Studio host facts the BFF exposes (#358): one Elsa tenant per Application host. */
export interface ElsaStudioHost {
  platformDomain: string
  port: number
}

// #358 / #214: Elsa Studio runs on the Application's own host and its own port, never on the
// platform domain, which has no Elsa tenant and no Keycloak redirect URI.
export function definitionHref(slug: string, kind: string, key: string, elsa?: ElsaStudioHost | null): string {
  if (kind === 'Workflow') {
    const path = `/workflows/definitions/${encodeURIComponent(key)}/edit`
    return elsa
      ? `https://${encodeURIComponent(slug)}.${elsa.platformDomain}:${elsa.port}${path}`
      : path
  }
  const segment = kind === 'Form' ? 'form' : kind
  return `/studio/${encodeURIComponent(slug)}/${segment}/${encodeURIComponent(key)}`
}

function ShellLink({ href, current, onNavigate, children, className }: {
  href: string
  current?: boolean
  onNavigate: (href: string) => void
  children: ReactNode
  className?: string
}) {
  return (
    <a href={href} aria-current={current ? 'page' : undefined} className={className}
      onClick={(event: MouseEvent<HTMLAnchorElement>) => {
        if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)
          return
        event.preventDefault()
        onNavigate(href)
      }}>
      {children}
    </a>
  )
}

function kindIcon(kind: string): ReactNode {
  switch (kind) {
    case 'DataModel':
      return <DatabaseIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Form':
      return <FileTextIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Workflow':
      return <WorkflowIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Page':
      return <LayoutTemplateIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Theme':
      return <PaletteIcon className="size-4 text-primary" aria-hidden="true" />
    case 'RolePermissions':
      return <ShieldCheckIcon className="size-4 text-primary" aria-hidden="true" />
    case 'EntryPoint':
      return <PlayCircleIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Menu':
      return <MenuIcon className="size-4 text-primary" aria-hidden="true" />
    case 'Rule':
      return <SparklesIcon className="size-4 text-primary" aria-hidden="true" />
    case 'DataOperation':
      return <WebhookIcon className="size-4 text-primary" aria-hidden="true" />
    default:
      return <FileCodeIcon className="size-4 text-primary" aria-hidden="true" />
  }
}

const navItemClass = cn(
  'flex min-h-10 items-center gap-2.5 rounded-lg px-3 py-2 text-sm font-medium transition-colors',
  'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
)

export default function StudioShell({ initialSlug }: StudioShellProps) {
  const { t, locale, dir } = useLocale()
  const [route, setRoute] = useState<Route>(() => readRoute(location.pathname, initialSlug))
  const [applications, setApplications] = useState<ApplicationEntry[]>([])
  const [appFilter, setAppFilter] = useState('')
  const [loadedList, setLoadedList] = useState<{ slug: string; items: DefinitionEntry[] } | null>(null)
  const [listVersion, setListVersion] = useState(0)
  const [notice, setNotice] = useState<Notice | null>(null)
  const [elsa, setElsa] = useState<ElsaStudioHost | null>(null)
  const [userName, setUserName] = useState<string | undefined>(undefined)
  const [pendingDelete, setPendingDelete] = useState<DefinitionEntry | null>(null)
  const [deletingRow, setDeletingRow] = useState(false)
  const [editorDirty, setEditorDirty] = useState(false)
  const [pendingHref, setPendingHref] = useState<string | null>(null)
  const currentPath = useRef(location.pathname)
  const deleteTriggerRef = useRef<HTMLButtonElement | null>(null)

  // #358: the Workflow link's Elsa host comes from the BFF, never a hard-coded domain or port.
  useEffect(() => {
    let active = true
    void fetch('/bff/user', { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body !== 'object' || body === null) return
        const host = body as {
          platformDomain?: unknown
          elsaStudioPort?: unknown
          name?: unknown
          username?: unknown
        }
        if (typeof host.platformDomain === 'string' && typeof host.elsaStudioPort === 'number')
          setElsa({ platformDomain: host.platformDomain, port: host.elsaStudioPort })
        const displayName = typeof host.name === 'string' && host.name.trim() !== ''
          ? host.name
          : typeof host.username === 'string' && host.username.trim() !== ''
            ? host.username
            : undefined
        if (displayName) setUserName(displayName)
      })
      .catch(() => { /* signed out: the relative /workflows fallback stays */ })
    return () => { active = false }
  }, [])

  useEffect(() => {
    const onPopState = () => {
      // #530: Back has already changed the address. Put it back while the reader decides.
      if (editorDirty && location.pathname !== currentPath.current) {
        const target = location.pathname
        history.pushState(null, '', currentPath.current)
        setPendingHref(target)
        return
      }
      currentPath.current = location.pathname
      setRoute(readRoute(location.pathname, initialSlug))
    }
    window.addEventListener('popstate', onPopState)
    return () => window.removeEventListener('popstate', onPopState)
  }, [initialSlug, editorDirty])

  useEffect(() => {
    let active = true
    void fetch('/api/design/applications', { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active) return
        if (response.status === 401) { signIn(); return }
        if (!response.ok) {
          setNotice({ key: 'studio.loadFailed', detail: `${response.status}` })
          return
        }
        const body: unknown = await response.json()
        setApplications(typeof body === 'object' && body !== null && 'applications' in body && Array.isArray(body.applications)
          ? body.applications as ApplicationEntry[] : [])
      })
      .catch(() => { if (active) setNotice({ key: 'studio.loadFailed' }) })
    return () => { active = false }
  }, [])

  useEffect(() => {
    if (!route.slug) return
    let active = true
    const requestedSlug = route.slug
    void fetch(`/api/design/applications/${encodeURIComponent(requestedSlug)}/definitions`, { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active) return
        if (!response.ok) {
          setNotice({ key: 'studio.loadFailed', detail: `${response.status}` })
          return
        }
        const body: unknown = await response.json()
        const items = typeof body === 'object' && body !== null && 'definitions' in body && Array.isArray(body.definitions)
          ? body.definitions as DefinitionEntry[] : []
        setLoadedList({ slug: requestedSlug, items })
      })
      .catch(() => { if (active) setNotice({ key: 'studio.loadFailed' }) })
    return () => { active = false }
  }, [route.slug, listVersion])

  function applyNavigation(href: string) {
    setEditorDirty(false)
    setNotice(null)
    history.pushState(null, '', href)
    currentPath.current = location.pathname
    setRoute(readRoute(location.pathname, initialSlug))
  }

  function navigate(href: string) {
    if (editorDirty) {
      setPendingHref(href)
      return
    }
    applyNavigation(href)
  }

  function handleDefinitionDeleted() {
    setEditorDirty(false)
    setListVersion((version) => version + 1)
    if (slug) applyNavigation(`/studio/${encodeURIComponent(slug)}`)
    setNotice({ key: 'studio.deleteSuccess', variant: 'success' })
  }

  async function confirmRowDelete() {
    if (!slug || !pendingDelete) return
    const target = pendingDelete
    setDeletingRow(true)
    setNotice(null)
    try {
      const response = await fetch(
        `/api/design/applications/${encodeURIComponent(slug)}/definitions/${encodeURIComponent(target.kind)}/${encodeURIComponent(target.key)}`,
        {
          method: 'DELETE',
          credentials: 'same-origin',
          headers: { 'X-CSRF-Token': await csrfToken() },
        },
      )
      if (response.status === 404) {
        const body: unknown = await response.json().catch(() => undefined)
        const errorCode = typeof body === 'object' && body !== null && 'error' in body ? body.error : undefined
        setNotice(errorCode === 'unknown_application'
          ? { key: 'studio.deleteFailed', detail: '404', variant: 'destructive' }
          : { key: 'studio.noDraft', variant: 'destructive' })
        return
      }
      if (!response.ok) {
        setNotice({ key: 'studio.deleteFailed', detail: `${response.status}`, variant: 'destructive' })
        return
      }
      setNotice({ key: 'studio.deleteSuccess', variant: 'success' })
      setListVersion((version) => version + 1)
    } catch {
      setNotice({ key: 'studio.deleteFailed', variant: 'destructive' })
    } finally {
      setDeletingRow(false)
      setPendingDelete(null)
    }
  }

  const slug = route.slug
  const definitions = slug && loadedList?.slug === slug ? loadedList.items : null
  const selectedApp = applications.find((application) => application.slug === slug)
  const filteredApplications = useMemo(() => {
    const query = appFilter.trim().toLowerCase()
    if (!query) return applications
    return applications.filter((application) =>
      application.name.toLowerCase().includes(query) || application.slug.toLowerCase().includes(query))
  }, [applications, appFilter])
  const sortedDefinitions = useMemo(() => {
    if (!definitions) return null
    return [...definitions].sort((a, b) => {
      const kindDiff = definitionKinds.indexOf(a.kind) - definitionKinds.indexOf(b.kind)
      if (kindDiff !== 0) return kindDiff
      return a.key.localeCompare(b.key)
    })
  }, [definitions])

  return (
    <AppShell
      title={t('studio.shellTitle')}
      brandWordmark="Genesis Studio"
      brandHref="/studio"
      appSwitcher={{
        current: 'studio',
        workspaceHref: '/',
        studioHref: '/studio',
      }}
      userName={userName}
      navLabel={t('studio.applications')}
      navHeader={(
        <div className="mb-3 space-y-2.5">
          <div className="flex items-center justify-between gap-2 px-1">
            <h2 className="text-[0.6875rem] font-semibold uppercase tracking-wider text-muted-foreground">
              {t('studio.applications')}
            </h2>
            <a
              href="/admin"
              className="inline-flex items-center gap-1 rounded-md px-1.5 py-0.5 text-[0.6875rem] font-medium text-primary hover:bg-[var(--primary-soft)]"
            >
              <PlusIcon className="size-3" aria-hidden="true" />
              <span>{t('studio.newApplication')}</span>
            </a>
          </div>
          {applications.length > 0 && (
            <div className="relative">
              <SearchIcon
                aria-hidden="true"
                className="pointer-events-none absolute start-2.5 top-1/2 size-3.5 -translate-y-1/2 text-muted-foreground"
              />
              <Input
                value={appFilter}
                onChange={(event) => setAppFilter(event.target.value)}
                placeholder={t('studio.searchApplications')}
                aria-label={t('studio.searchApplications')}
                className="h-8 ps-8 text-xs"
              />
            </div>
          )}
        </div>
      )}
      navItems={filteredApplications.map((application) => {
        const href = `/studio/${encodeURIComponent(application.slug)}`
        return {
          href,
          label: application.name,
          icon: <AppWindowIcon />,
          current: application.slug === route.slug,
          onNavigate: (event) => {
            if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)
              return
            event.preventDefault()
            navigate(href)
          },
        }
      })}
      navEmpty={(
        <p className="px-3 text-sm text-muted-foreground">
          {applications.length === 0 ? t('studio.noApplications') : t('studio.noMatchingApps')}
        </p>
      )}
      navFooter={slug ? (
        <div className="mt-4 space-y-1 border-t border-border pt-3">
          <ShellLink
            href={`/studio/${encodeURIComponent(slug)}`}
            current={!route.kind && route.screen !== 'review'}
            onNavigate={navigate}
            className={cn(
              navItemClass,
              !route.kind && route.screen !== 'review'
                ? 'bg-[var(--primary-soft)] font-semibold text-primary'
                : 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground',
            )}
          >
            <LayersIcon className="size-4 shrink-0" aria-hidden="true" />
            <span>{t('studio.definitions')}</span>
          </ShellLink>
          <ShellLink
            href={`/studio/${encodeURIComponent(slug)}/reports`}
            current={route.screen === 'reports'}
            onNavigate={navigate}
            className={cn(
              navItemClass,
              route.screen === 'reports'
                ? 'bg-[var(--primary-soft)] font-semibold text-primary'
                : 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground',
            )}
          >
            <FileTextIcon className="size-4 shrink-0" aria-hidden="true" />
            <span>{t('studio.reports')}</span>
          </ShellLink>
          <a
            href={elsa ? `https://${encodeURIComponent(slug)}.${elsa.platformDomain}:${elsa.port}/workflows/definitions` : '/workflows/definitions'}
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}
          >
            <WorkflowIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            <span>{t('studio.workflowDesigner')}</span>
          </a>
          <a
            href="/admin"
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}
          >
            <UsersIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            <span>{t('studio.membersRoles')}</span>
          </a>
          <ShellLink
            href={`/review?application=${encodeURIComponent(slug)}`}
            current={route.screen === 'review'}
            onNavigate={navigate}
            className={cn(
              navItemClass,
              route.screen === 'review'
                ? 'bg-[var(--primary-soft)] font-semibold text-primary'
                : 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground',
            )}
          >
            <CheckSquareIcon className="size-4 shrink-0" aria-hidden="true" />
            <span>{t('review.title')}</span>
          </ShellLink>
          {selectedApp?.hasActiveRelease
            && selectedApp.roles.some((role) => role === 'creator' || role === 'reviewer') && (
            <a
              href={`/api/runtime/${encodeURIComponent(slug)}/v${selectedApp.apiMajor ?? 1}/docs`}
              target="_blank"
              rel="noopener noreferrer"
              className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}
            >
              <FileCodeIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
              <span>{t('studio.api')}</span>
            </a>
          )}
        </div>
      ) : undefined}
    >
      <div className="space-y-6">
        {notice && (
          <Alert variant={notice.variant ?? 'destructive'}>
            <AlertDescription role="status" aria-live="polite">
              {t(notice.key)}{notice.detail ? ` (${notice.detail})` : ''}
            </AlertDescription>
          </Alert>
        )}
        {!slug ? (
          <EmptyState
            icon={<LayersIcon className="size-6" aria-hidden="true" />}
            title={t('studio.pickApplication')}
            description={t('studio.pickApplicationHint')}
            action={(
              <Button asChild variant="outline" size="sm">
                <a href="/admin">{t('studio.newApplication')}</a>
              </Button>
            )}
          />
        ) : route.screen === 'review' ? (
          <ReviewScreen application={slug} lang={locale} />
        ) : route.screen === 'reports' ? (
          <ReportsPage
            key={slug}
            application={slug}
            canCreate={!selectedApp || selectedApp.roles.some((role) => role === 'creator' || role === 'admin')}
            onOpen={(key) => navigate(definitionHref(slug, 'Report', key))}
          />
        ) : route.kind === 'Report' && route.key !== undefined ? (
          <section aria-labelledby="editor-title" className="space-y-5">
            <PageHeader
              title={`${t('studio.designerTitle')} · ${route.key}`}
              headingId="editor-title"
              eyebrow={selectedApp?.name ?? slug}
              breadcrumbs={[
                {
                  label: t('studio.reports'),
                  href: `/studio/${encodeURIComponent(slug)}/reports`,
                  onNavigate: () => navigate(`/studio/${encodeURIComponent(slug)}/reports`),
                },
                { label: `${t('studio.designerTitle')} · ${route.key}` },
              ]}
            />
            <ReportDesignerFrame
              key={`${slug}/${route.key}`}
              application={slug}
              definitionKey={route.key}
              elsa={elsa}
              onSaved={() => setListVersion((version) => version + 1)}
              onSubmit={() => navigate(`/review?application=${encodeURIComponent(slug)}`)}
            />
          </section>
        ) : route.kind && route.key !== undefined ? (
          <section aria-labelledby="editor-title" className="space-y-5">
            <PageHeader
              title={`${route.kind} · ${route.key}`}
              headingId="editor-title"
              eyebrow={selectedApp?.name ?? slug}
              breadcrumbs={[
                {
                  label: t('studio.definitions'),
                  href: `/studio/${encodeURIComponent(slug)}`,
                  onNavigate: () => navigate(`/studio/${encodeURIComponent(slug)}`),
                },
                { label: `${route.kind} · ${route.key}` },
              ]}
            />
            {route.kind === 'Form' ? (
              <StudioApp key={`${slug}/${route.key}`} application={slug} definitionKey={route.key} />
            ) : route.kind === 'DataModel' ? (
              <DataModelDesigner application={slug} entity={route.key} onDeleted={handleDefinitionDeleted}
                switchApplicationId={selectedApp?.roles.some((role) => role === 'reviewer' || role === 'admin')
                  ? selectedApp.id : undefined} />
            ) : route.kind === 'Page' ? (
              <PageDefinitionEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)}
                onDeleted={handleDefinitionDeleted}
                onDirtyChange={setEditorDirty} />
            ) : route.kind === 'Theme' ? (
              <ThemeDefinitionEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            ) : route.kind === 'EntryPoint' ? (
              <EntryPointEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)}
                onDeleted={handleDefinitionDeleted}
                onDirtyChange={setEditorDirty} />
            ) : route.kind === 'RolePermissions' ? (
              <RolePermissionsEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)}
                onDeleted={handleDefinitionDeleted}
                onDirtyChange={setEditorDirty} />
            ) : route.kind === 'Menu' ? (
              <MenuEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)}
                onDeleted={handleDefinitionDeleted}
                onDirtyChange={setEditorDirty} />
            ) : (
              <JsonDefinitionEditor key={`${slug}/${route.kind}/${route.key}`}
                application={slug} kind={route.kind} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)}
                onDeleted={handleDefinitionDeleted} />
            )}
          </section>
        ) : (
          <div className="space-y-6">
            <PageHeader
              title={t('studio.definitions')}
              eyebrow={selectedApp?.name ?? slug}
              actions={sortedDefinitions !== null ? (
                <Badge variant="gold" className="egx-tabular">
                  {t('studio.countDefinitions').replace('{count}', String(sortedDefinitions.length))}
                </Badge>
              ) : undefined}
            />

            <Card>
              <CardHeader className="pb-3">
                <CardTitle className="flex items-center gap-2 text-base font-semibold">
                  <PlusCircleIcon className="size-4 text-primary" aria-hidden="true" />
                  <span>{t('studio.newDefinition')}</span>
                </CardTitle>
              </CardHeader>
              <CardContent>
                <NewDefinition open={(kind, key) => {
                  if (kind === 'Workflow') location.href = elsa ? `https://${encodeURIComponent(slug)}.${elsa.platformDomain}:${elsa.port}/workflows/definitions` : '/workflows/definitions'
                  else navigate(definitionHref(slug, kind, key))
                }} />
              </CardContent>
            </Card>

            {sortedDefinitions === null ? (
              <div role="status" aria-label={t('common.loading')} className="space-y-3">
                <Skeleton className="h-10 w-full" />
                <Skeleton className="h-10 w-full" />
                <Skeleton className="h-10 w-2/3" />
              </div>
            ) : sortedDefinitions.length === 0 ? (
              <EmptyState
                icon={<LayersIcon className="size-6" aria-hidden="true" />}
                title={t('studio.noDefinitions')}
                description={t('studio.emptyHint')}
              />
            ) : (
              <Card>
                <CardContent className="pt-6">
                  <Table>
                    <TableHeader>
                      <TableRow>
                        <TableHead>{t('studio.kind')}</TableHead>
                        <TableHead>{t('studio.key')}</TableHead>
                        <TableHead>{t('studio.draft')}</TableHead>
                        <TableHead>{t('studio.active')}</TableHead>
                        <TableHead>{t('studio.status')}</TableHead>
                        <TableHead className="text-end">{t('studio.actions')}</TableHead>
                      </TableRow>
                    </TableHeader>
                    <TableBody>
                      {sortedDefinitions.map((definition) => {
                        const differs = definition.activeVersion !== null && definition.differsFromActive
                        const notPublished = definition.activeVersion === null
                        return (
                          <TableRow key={`${definition.kind}/${definition.key}`}>
                            <TableCell>
                              <span className="inline-flex items-center gap-2 font-medium text-foreground">
                                {kindIcon(definition.kind)}
                                <span>{definition.kind}</span>
                              </span>
                            </TableCell>
                            <TableCell>
                              {definition.kind === 'Workflow' ? (
                                <a className="font-medium text-primary underline-offset-4 hover:underline"
                                  href={definitionHref(slug, definition.kind, definition.key, elsa)}>{definition.key}</a>
                              ) : (
                                <ShellLink
                                  className="font-medium text-primary underline-offset-4 hover:underline"
                                  href={definitionHref(slug, definition.kind, definition.key)} onNavigate={navigate}
                                >
                                  {definition.kind} · {definition.key}
                                </ShellLink>
                              )}
                            </TableCell>
                            <TableCell className="egx-tabular text-muted-foreground">
                              {t('studio.draftRevision').replace('{revision}', String(definition.draftRevision))}
                            </TableCell>
                            <TableCell className="egx-tabular text-muted-foreground">
                              {notPublished
                                ? t('studio.noActiveVersion')
                                : t('studio.activeVersion').replace('{version}', String(definition.activeVersion))}
                            </TableCell>
                            <TableCell>
                              <StatusBadge
                                tone={notPublished ? 'neutral' : differs ? 'warning' : 'success'}
                                icon={notPublished
                                  ? <ClockIcon aria-hidden="true" />
                                  : differs
                                    ? <ClockIcon aria-hidden="true" />
                                    : <CheckCircle2Icon aria-hidden="true" />}
                              >
                                {t(notPublished ? 'studio.notPublished'
                                  : differs ? 'studio.differsFromActive' : 'studio.matchesActive')}
                              </StatusBadge>
                            </TableCell>
                            <TableCell className="text-end">
                              {notPublished ? (
                                <Button
                                  type="button"
                                  variant="destructive"
                                  aria-label={`${t('studio.deleteDraft')}: ${definition.kind} · ${definition.key}`}
                                  onClick={(event) => {
                                    deleteTriggerRef.current = event.currentTarget
                                    setPendingDelete(definition)
                                  }}
                                >
                                  <Trash2Icon className="size-4" aria-hidden="true" />
                                  <span>{t('studio.deleteDraft')}</span>
                                </Button>
                              ) : (
                                <Badge
                                  variant="secondary"
                                  title={t('studio.publishedPermanent')}
                                  aria-description={t('studio.publishedPermanent')}
                                >
                                  <LockIcon aria-hidden="true" />
                                  <span className="sr-only">{t('studio.publishedPermanent')}</span>
                                </Badge>
                              )}
                            </TableCell>
                          </TableRow>
                        )
                      })}
                    </TableBody>
                  </Table>
                </CardContent>
              </Card>
            )}
            <DeleteDraftDialog
              open={pendingDelete !== null}
              mode="delete"
              definitionLabel={pendingDelete ? `${pendingDelete.kind} · ${pendingDelete.key}` : undefined}
              busy={deletingRow}
              triggerRef={deleteTriggerRef}
              onOpenChange={(open) => {
                if (!open && !deletingRow) setPendingDelete(null)
              }}
              onConfirm={() => {
                void confirmRowDelete()
              }}
            />
          </div>
        )}
      </div>
      <Dialog open={pendingHref !== null} onOpenChange={(open) => { if (!open) setPendingHref(null) }}>
        <DialogContent dir={dir} lang={locale}>
          <DialogHeader>
            <DialogTitle>{t('studio.unsavedChangesTitle')}</DialogTitle>
            <DialogDescription>{t('studio.unsavedChangesBody')}</DialogDescription>
          </DialogHeader>
          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => setPendingHref(null)}>
              {t('studio.stay')}
            </Button>
            <Button
              type="button"
              variant="destructive"
              onClick={() => {
                const target = pendingHref
                setPendingHref(null)
                if (target) applyNavigation(target)
              }}
            >
              {t('studio.leave')}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </AppShell>
  )
}
