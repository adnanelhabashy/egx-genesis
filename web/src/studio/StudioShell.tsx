import { useEffect, useState, type MouseEvent, type ReactNode } from 'react'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import AppShell from '../ui/AppShell'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { cn } from '../ui/lib/utils'
import DataModelDesigner from './DataModelDesigner'
import JsonDefinitionEditor from './JsonDefinitionEditor'
import NewDefinition from './NewDefinition'
import { PageDefinitionEditor } from './PageEditor'
import ReviewScreen from './ReviewScreen'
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
  screen?: 'review'
}

type Notice = { key: StringKey; detail?: string }

const definitionKinds = [
  'Form', 'DataModel', 'Workflow', 'RolePermissions', 'Rule', 'EntryPoint', 'Endpoint',
  'Grid', 'ReportingView', 'Page', 'Dashboard', 'Theme', 'Layout', 'Menu',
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

const navItemClass = cn(
  'flex min-h-10 items-center gap-2 rounded-md px-3 py-2 text-sm font-medium transition-colors',
  'outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50',
)

export default function StudioShell({ initialSlug }: StudioShellProps) {
  const { t, locale } = useLocale()
  const [route, setRoute] = useState<Route>(() => readRoute(location.pathname, initialSlug))
  const [applications, setApplications] = useState<ApplicationEntry[]>([])
  const [loadedList, setLoadedList] = useState<{ slug: string; items: DefinitionEntry[] } | null>(null)
  const [listVersion, setListVersion] = useState(0)
  const [notice, setNotice] = useState<Notice | null>(null)
  const [elsa, setElsa] = useState<ElsaStudioHost | null>(null)

  // #358: the Workflow link's Elsa host comes from the BFF, never a hard-coded domain or port.
  useEffect(() => {
    let active = true
    void fetch('/bff/user', { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body !== 'object' || body === null) return
        const host = body as { platformDomain?: unknown; elsaStudioPort?: unknown }
        if (typeof host.platformDomain === 'string' && typeof host.elsaStudioPort === 'number')
          setElsa({ platformDomain: host.platformDomain, port: host.elsaStudioPort })
      })
      .catch(() => { /* signed out: the relative /workflows fallback stays */ })
    return () => { active = false }
  }, [])

  useEffect(() => {
    const onPopState = () => setRoute(readRoute(location.pathname, initialSlug))
    window.addEventListener('popstate', onPopState)
    return () => window.removeEventListener('popstate', onPopState)
  }, [initialSlug])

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

  function navigate(href: string) {
    history.pushState(null, '', href)
    setRoute(readRoute(location.pathname, initialSlug))
  }

  const slug = route.slug
  const definitions = slug && loadedList?.slug === slug ? loadedList.items : null

  return (
    <AppShell
      title={t('studio.shellTitle')}
      navLabel={t('studio.applications')}
      navHeader={(
        <h2 className="mb-2 px-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
          {t('studio.applications')}
        </h2>
      )}
      navItems={applications.map((application) => {
        const href = `/studio/${encodeURIComponent(application.slug)}`
        return {
          href,
          label: application.name,
          current: application.slug === route.slug,
          onNavigate: (event) => {
            if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)
              return
            event.preventDefault()
            navigate(href)
          },
        }
      })}
      navEmpty={<p className="px-3 text-sm text-muted-foreground">{t('studio.noApplications')}</p>}
      navFooter={slug ? (
        <div className="mt-4 space-y-1 border-t border-border pt-3">
          <ShellLink href={`/studio/${encodeURIComponent(slug)}`} onNavigate={navigate}
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}>
            {t('studio.definitions')}
          </ShellLink>
          <a href={elsa ? `https://${encodeURIComponent(slug)}.${elsa.platformDomain}:${elsa.port}/workflows/definitions` : '/workflows/definitions'}
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}>
            {t('studio.workflowDesigner')}
          </a>
          <a href="/admin"
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}>
            {t('studio.membersRoles')}
          </a>
          <ShellLink
            href={`/review?application=${encodeURIComponent(slug)}`}
            onNavigate={navigate}
            className={cn(navItemClass, 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground')}
          >
            {t('review.title')}
          </ShellLink>
        </div>
      ) : undefined}
    >
      <div className="space-y-6">
        {notice && (
          <Alert variant="destructive">
            <AlertDescription>{t(notice.key)}{notice.detail ? ` (${notice.detail})` : ''}</AlertDescription>
          </Alert>
        )}
        {!slug ? (
          <Card>
            <CardContent className="p-6 text-sm text-muted-foreground">{t('studio.pickApplication')}</CardContent>
          </Card>
        ) : route.screen === 'review' ? (
          <ReviewScreen application={slug} lang={locale} />
        ) : route.kind && route.key !== undefined ? (
          <section aria-labelledby="editor-title" className="space-y-4">
            <h2 id="editor-title" className="text-xl font-semibold tracking-tight">{route.kind} · {route.key}</h2>
            {route.kind === 'Form' ? (
              <StudioApp key={`${slug}/${route.key}`} application={slug} definitionKey={route.key} />
            ) : route.kind === 'DataModel' ? (
              <DataModelDesigner application={slug} entity={route.key} />
            ) : route.kind === 'Page' ? (
              <PageDefinitionEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            ) : route.kind === 'Theme' ? (
              <ThemeDefinitionEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            ) : (
              <JsonDefinitionEditor key={`${slug}/${route.kind}/${route.key}`}
                application={slug} kind={route.kind} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            )}
          </section>
        ) : (
          <Card>
            <CardHeader>
              <CardTitle>
                <h2 className="text-xl font-semibold tracking-tight">{t('studio.definitions')}</h2>
              </CardTitle>
            </CardHeader>
            <CardContent className="space-y-6">
              <div className="rounded-lg border border-border bg-muted/40 p-4">
                <h3 className="mb-3 text-sm font-semibold">{t('studio.newDefinition')}</h3>
                <NewDefinition open={(kind, key) => {
                  if (kind === 'Workflow') location.href = elsa ? `https://${encodeURIComponent(slug)}.${elsa.platformDomain}:${elsa.port}/workflows/definitions` : '/workflows/definitions'
                  else navigate(definitionHref(slug, kind, key))
                }} />
              </div>
              {definitions === null ? (
                <div role="status" aria-label={t('common.loading')} className="space-y-3">
                  <Skeleton className="h-10 w-full" />
                  <Skeleton className="h-10 w-full" />
                  <Skeleton className="h-10 w-2/3" />
                </div>
              ) : definitions.length === 0 ? (
                <div className="py-8 text-center">
                  <p className="text-base font-medium">{t('studio.noDefinitions')}</p>
                  <p className="mx-auto mt-1 max-w-lg text-sm text-muted-foreground">{t('studio.emptyHint')}</p>
                </div>
              ) : (
                <Table>
                  <TableHeader>
                    <TableRow>
                      <TableHead>{t('studio.kind')}</TableHead>
                      <TableHead>{t('studio.key')}</TableHead>
                      <TableHead>{t('studio.draft')}</TableHead>
                      <TableHead>{t('studio.active')}</TableHead>
                      <TableHead>{t('studio.status')}</TableHead>
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {definitions.map((definition) => (
                      <TableRow key={`${definition.kind}/${definition.key}`}>
                        <TableCell>{definition.kind}</TableCell>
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
                        <TableCell>{t('studio.draftRevision').replace('{revision}', String(definition.draftRevision))}</TableCell>
                        <TableCell>{definition.activeVersion === null
                          ? t('studio.noActiveVersion')
                          : t('studio.activeVersion').replace('{version}', String(definition.activeVersion))}</TableCell>
                        <TableCell>
                          <Badge variant={definition.activeVersion !== null && definition.differsFromActive ? 'destructive' : 'secondary'}>
                            {t(definition.activeVersion === null ? 'studio.notPublished'
                              : definition.differsFromActive ? 'studio.differsFromActive' : 'studio.matchesActive')}
                          </Badge>
                        </TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}
            </CardContent>
          </Card>
        )}
      </div>
    </AppShell>
  )
}
