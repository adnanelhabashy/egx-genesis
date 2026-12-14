import { useEffect, useState, type MouseEvent, type ReactNode } from 'react'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import DataModelDesigner from './DataModelDesigner'
import JsonDefinitionEditor from './JsonDefinitionEditor'
import { PageDefinitionEditor } from './PageEditor'
import ReviewScreen from './ReviewScreen'
import StudioApp from './StudioApp'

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

function ShellLink({ href, current, onNavigate, children }: {
  href: string
  current?: boolean
  onNavigate: (href: string) => void
  children: ReactNode
}) {
  return (
    <a href={href} aria-current={current ? 'page' : undefined}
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
    <div className="egx-studio-shell">
      <header>
        <h1>{t('studio.shellTitle')}</h1>
        <LanguageSwitch />
      </header>
      <nav aria-label={t('studio.applications')}>
        <h2>{t('studio.applications')}</h2>
        {applications.length === 0
          ? <p>{t('studio.noApplications')}</p>
          : <ul>{applications.map((application) => (
              <li key={application.id}>
                <ShellLink href={`/studio/${encodeURIComponent(application.slug)}`}
                  current={application.slug === route.slug} onNavigate={navigate}>
                  {application.name}
                </ShellLink>
              </li>
            ))}</ul>}
        {slug && (
          <p>
            <ShellLink href={`/review?application=${encodeURIComponent(slug)}`} onNavigate={navigate}>
              {t('review.title')}
            </ShellLink>
          </p>
        )}
      </nav>
      <main>
        {notice && <p role="alert">{t(notice.key)}{notice.detail ? ` (${notice.detail})` : ''}</p>}
        {!slug ? (
          <p>{t('studio.pickApplication')}</p>
        ) : route.screen === 'review' ? (
          <ReviewScreen application={slug} lang={locale} />
        ) : route.kind && route.key !== undefined ? (
          <>
            <h2>{route.kind} · {route.key}</h2>
            {route.kind === 'Form' ? (
              <StudioApp key={`${slug}/${route.key}`} application={slug} definitionKey={route.key} />
            ) : route.kind === 'DataModel' ? (
              <DataModelDesigner application={slug} entity={route.key} />
            ) : route.kind === 'Page' ? (
              <PageDefinitionEditor key={`${slug}/${route.key}`}
                application={slug} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            ) : (
              <JsonDefinitionEditor key={`${slug}/${route.kind}/${route.key}`}
                application={slug} kind={route.kind} definitionKey={route.key}
                onSaved={() => setListVersion((version) => version + 1)} />
            )}
          </>
        ) : (
          <>
            <h2>{t('studio.definitions')}</h2>
            {definitions === null ? (
              <p>{t('common.loading')}</p>
            ) : definitions.length === 0 ? (
              <p>{t('studio.noDefinitions')}</p>
            ) : (
              <table>
                <thead>
                  <tr><th>{t('studio.kind')}</th><th>{t('studio.key')}</th><th>{t('studio.draft')}</th><th>{t('studio.active')}</th><th>{t('studio.status')}</th></tr>
                </thead>
                <tbody>
                  {definitions.map((definition) => (
                    <tr key={`${definition.kind}/${definition.key}`}>
                      <td>{definition.kind}</td>
                      <td>
                        {definition.kind === 'Workflow' ? (
                          <a href={definitionHref(slug, definition.kind, definition.key, elsa)}>{definition.key}</a>
                        ) : (
                          <ShellLink href={definitionHref(slug, definition.kind, definition.key)} onNavigate={navigate}>
                            {definition.kind} · {definition.key}
                          </ShellLink>
                        )}
                      </td>
                      <td>{t('studio.draftRevision').replace('{revision}', String(definition.draftRevision))}</td>
                      <td>{definition.activeVersion === null
                        ? t('studio.noActiveVersion')
                        : t('studio.activeVersion').replace('{version}', String(definition.activeVersion))}</td>
                      <td>{t(definition.activeVersion === null ? 'studio.notPublished'
                        : definition.differsFromActive ? 'studio.differsFromActive' : 'studio.matchesActive')}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
          </>
        )}
      </main>
    </div>
  )
}
