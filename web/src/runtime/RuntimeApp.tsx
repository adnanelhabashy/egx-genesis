// The Runtime shell (#177): a header with the Application's name, the language switch and
// sign-out, a Home / My tasks navigation, and routes on location.pathname without a router
// dependency. Home keeps the active Release's Form by stable key (#211) as its Start
// section; #178 replaces it with the Entry Points.
import { useEffect, useState } from 'react'
import {
  ArrowRightIcon,
  ArrowRightLeftIcon,
  BellIcon,
  CheckCircle2Icon,
  CompassIcon,
  FileCodeIcon,
  HomeIcon,
  InboxIcon,
  KeyRoundIcon,
  PenToolIcon,
  ShieldCheckIcon,
} from 'lucide-react'
import { csrfToken } from '../csrf'
import FormRenderer from '../forms/FormRenderer'
import { readLookupMap, type LookupMap } from '../forms/lookup'
import { isFormSchema, type FormSchema } from '../forms/schema'
import { defaultTheme, type ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import AdminApp, { AdminPartnerUsers, AdminPartners, AdminReleases } from './admin/AdminApp'
import { AdminStorageSwitch } from './admin/StorageSwitchScreen'
import { DataSourcesScreen } from './admin/DataSourcesScreen'
import { IncidentsPage } from './admin/IncidentsScreen'
import AuditScreen from './admin/AuditScreen'
import EmailDesigner from './admin/EmailDesigner'
import { AdminOffboard } from './admin/OffboardScreen'
import TokensScreen from './account/TokensScreen'
import TotpScreen from './account/TotpScreen'
import Delegation from './Delegation'
import { NotificationsBell, type NotificationItem } from './Notifications'
import OutageBanner, { type OutageNotice } from './OutageBanner'
import { PrivacyPage } from './PrivacyPage'
import MyDisclosures from './MyDisclosures'
import RecordPage from './RecordPage'
import ReportViewer from './ReportViewer'
import defaultRenderers from './defaultRenderers'
import { isPageDefinition, type PageDefinition } from './pageSchema'
import PageNav, { type PageLink } from './PageNav'
import PageRenderer from './PageRenderer'
import Shell, { type MenuItem } from './Shell'
import StartScreen, { type EntryPoint } from './StartScreen'
import { startRefused } from './startError'
import TaskInbox from './TaskInbox'
import TaskScreen from './TaskScreen'

type Message = { key: StringKey; detail?: string }

interface RuntimeContext {
  applicationId: string
  userId: string
  slug: string
  name: string
  apiMajor?: number
  partnerMode: string
  canDesign?: boolean
  canInvoke?: boolean
}

type RuntimeAppProps = { formKey?: string }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

const TASK_PATH = /^\/tasks\/([^/]+)$/
const RECORD_PATH = /^\/records\/([^/]+)\/([^/]+)$/
const REPORT_PATH = /^\/reports\/([^/]+)$/
const PAGE_PATH = /^(?:\/runtime)?\/pages\/([^/]+)$/
const ENTRY_POINT_PATH = /^\/runtime\/entry-points\/([^/]+)$/
const RELEASES_PATH = /^\/admin\/applications\/([^/]+)\/releases$/
const DATA_SOURCES_PATH = /^\/admin\/applications\/([^/]+)\/data-sources$/
const INCIDENTS_PATH = /^\/admin\/applications\/([^/]+)\/incidents$/
const PARTNER_PATH = /^\/admin\/partners\/([^/]+)$/
const STORAGE_SWITCH_PATH = /^\/admin\/applications\/([^/]+)\/entities\/([^/]+)\/storage-switch$/

function readNotifications(body: unknown): NotificationItem[] | undefined {
  if (typeof body !== 'object' || body === null || !('items' in body)) return undefined
  const items = (body as { items?: unknown }).items
  return Array.isArray(items) ? items.filter(isNotificationItem) : undefined
}

function isNotificationItem(value: unknown): value is NotificationItem {
  if (typeof value !== 'object' || value === null) return false
  const item = value as Partial<NotificationItem>
  return typeof item.id === 'string' && typeof item.message === 'string' && typeof item.link === 'string'
}

function isOutageNotice(value: unknown): value is OutageNotice {
  if (typeof value !== 'object' || value === null) return false
  const item = value as Partial<OutageNotice>
  return typeof item.id === 'string' && typeof item.startsAt === 'string'
    && typeof item.endsAt === 'string' && typeof item.reason === 'string'
}

function isPageLink(value: unknown): value is PageLink {
  if (typeof value !== 'object' || value === null) return false
  const item = value as Partial<PageLink>
  return typeof item.key === 'string' && typeof item.order === 'number'
    && typeof item.title?.ar === 'string' && typeof item.title.en === 'string'
}

function PageView({ pageKey }: { pageKey: string }) {
  const { t } = useLocale()
  const [schema, setSchema] = useState<PageDefinition | null>(null)
  const [message, setMessage] = useState<StringKey | null>(null)
  const [signIn, setSignIn] = useState(false)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(`/api/runtime/pages/${encodeURIComponent(pageKey)}`, {
          credentials: 'same-origin',
        })
        if (!active) return
        if (response.status === 401) {
          setMessage('runtime.signIn')
          setSignIn(true)
          return
        }
        if (response.status === 404) { setMessage('error.notFound'); return }
        if (!response.ok) { setMessage('runtime.pageLoadFailed'); return }
        const body: unknown = await response.json()
        const parsed = typeof body === 'object' && body !== null && 'schema' in body ? body.schema : undefined
        if (!isPageDefinition(parsed)) { setMessage('runtime.pageLoadFailed'); return }
        setMessage(null)
        setSignIn(false)
        setSchema(parsed)
      } catch {
        if (active) setMessage('runtime.pageLoadFailed')
      }
    })()
    return () => { active = false }
  }, [pageKey])

  if (message) {
    return (
      <main>
        <section aria-live="polite" className="space-y-4">
          <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>
          {signIn && (
            <Button asChild>
              <a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}>
                {t('common.signIn')}
              </a>
            </Button>
          )}
        </section>
      </main>
    )
  }
  if (!schema) return <main><p role="status" aria-live="polite">{t('common.loading')}</p></main>
  return <PageRenderer schema={schema} pageKey={pageKey} renderers={defaultRenderers} />
}

function isMenuItem(value: unknown): value is MenuItem {
  if (typeof value !== 'object' || value === null) return false
  const item = value as Partial<MenuItem>
  return typeof item.key === 'string' && typeof item.path === 'string'
    && typeof item.label?.ar === 'string' && typeof item.label?.en === 'string'
}

function StartSection({
  formKey,
  theme,
  entryPointKey,
  userName,
  appTitle,
  notifications,
  onNavigateTasks,
  onOpenNotification,
}: {
  formKey: string
  theme: ThemeTokens
  entryPointKey?: string
  userName?: string
  appTitle: string
  notifications: NotificationItem[]
  onNavigateTasks: (event: { preventDefault: () => void }) => void
  onOpenNotification: (item: NotificationItem) => void
}) {
  const { t } = useLocale()
  const [entryPoints, setEntryPoints] = useState<EntryPoint[] | null>(null)
  const [form, setForm] = useState<FormSchema | null>(null)
  const [lookups, setLookups] = useState<LookupMap>({})
  const [message, setMessage] = useState<Message | null>({ key: 'common.loading' })
  const [signIn, setSignIn] = useState(false)

  // #178: the active Release's Entry Points the caller may start. When there are none, Home
  // keeps the Release's default Form (#177), so an Application without Entry Points still runs.
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/runtime/entry-points', { credentials: 'same-origin' })
        if (!active) return
        if (!response.ok) { setEntryPoints([]); return }
        const body: unknown = await response.json()
        const items = typeof body === 'object' && body !== null && 'items' in body
          && Array.isArray(body.items) ? body.items as EntryPoint[] : []
        setEntryPoints(items)
        if (items.length > 0) setMessage(null)
      } catch {
        // Fall back to the Release's default Form.
        if (active) setEntryPoints([])
      }
    })()
    return () => { active = false }
  }, [])

  useEffect(() => {
    if (entryPoints === null || entryPoints.length > 0) return
    let active = true
    void (async () => {
      const response = await fetch(`/api/runtime/forms/${encodeURIComponent(formKey)}`, {
        credentials: 'same-origin',
      })
      if (!active) return
      if (response.status === 401) {
        setMessage({ key: 'runtime.signIn' })
        setSignIn(true)
        return
      }
      // Membership is checked by /api/runtime/context; here a 403 only means nothing to start.
      if (response.status === 403) { setMessage({ key: 'runtime.nothingToStart' }); return }
      // 400 no_application: the platform host has no Application to start anything in.
      if (response.status === 400) { setMessage({ key: 'runtime.platformHome' }); return }
      if (response.status === 404) { setMessage({ key: 'runtime.noForm' }); return }
      if (!response.ok) { setMessage({ key: 'runtime.loadFailed', detail: `${response.status}` }); return }
      const body: unknown = await response.json()
      const content = readContent(body)
      const parsed: unknown = content === undefined ? undefined : JSON.parse(content)
      if (!isFormSchema(parsed)) { setMessage({ key: 'runtime.invalidSchema' }); return }
      setMessage(null)
      setLookups(readLookupMap(body))
      setForm(parsed)
    })().catch(() => { if (active) setMessage({ key: 'runtime.loadFailed' }) })
    return () => { active = false }
  }, [formKey, entryPoints])

  const onStart = async (key: string, data: Record<string, unknown>, startId?: string) => {
    startId ??= crypto.randomUUID()
    const token = await csrfToken()
    const response = await fetch(`/api/runtime/entry-points/${encodeURIComponent(key)}/start`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
      body: JSON.stringify({ startId, data }),
    })
    const body: unknown = await response.json().catch(() => undefined)
    if (!response.ok) throw startRefused(response.status, body)
    const started = body as { startId: string; recordId: string }
    return { startId: started.startId, recordId: started.recordId }
  }

  const unreadCount = notifications.filter((item) => !item.readAt).length
  const recentNotifications = notifications.slice(0, 3)

  return (
    <section aria-labelledby="start-title" className="space-y-6">
      <PageHeader
        headingId="start-title"
        eyebrow={appTitle}
        title={userName ? t('runtime.welcome').replace('{name}', userName) : t('runtime.home')}
        description={t('runtime.homeOverview')}
      />

      {!entryPointKey && (
        <div className="grid gap-4 md:grid-cols-2">
          <Card className="transition-[border-color,box-shadow] duration-150 hover:border-[var(--primary-border)] hover:shadow-[var(--shadow-elevated)]">
            <CardContent className="flex h-full flex-col justify-between gap-4 pt-6">
              <div className="flex items-start justify-between gap-3">
                <div className="space-y-1">
                  <p className="text-sm font-semibold text-foreground">{t('runtime.myTasks')}</p>
                  <p className="text-xs text-muted-foreground">{t('runtime.tasksSummaryHint')}</p>
                </div>
                <span className="flex size-10 shrink-0 items-center justify-center rounded-xl border border-[var(--primary-border)] bg-[var(--primary-soft)] text-primary">
                  <InboxIcon className="size-5" aria-hidden="true" />
                </span>
              </div>
              <div>
                <Button asChild variant="outline" size="sm">
                  <a href="/tasks" onClick={onNavigateTasks}>
                    <span>{t('runtime.openTasks')}</span>
                    <ArrowRightIcon className="size-3.5 rtl:rotate-180" aria-hidden="true" />
                  </a>
                </Button>
              </div>
            </CardContent>
          </Card>

          <Card>
            <CardContent className="space-y-3 pt-6">
              <div className="flex items-center justify-between gap-3">
                <div className="flex items-center gap-2">
                  <BellIcon className="size-4 text-[var(--gold)]" aria-hidden="true" />
                  <p className="text-sm font-semibold text-foreground">{t('runtime.recentNotifications')}</p>
                </div>
                {unreadCount > 0 && (
                  <Badge variant="gold" className="egx-tabular">{unreadCount}</Badge>
                )}
              </div>
              {recentNotifications.length === 0 ? (
                <p className="flex items-center gap-2 text-xs text-muted-foreground">
                  <CheckCircle2Icon className="size-3.5 text-[var(--success)]" aria-hidden="true" />
                  <span>{t('notifications.empty')}</span>
                </p>
              ) : (
                <ul className="space-y-1.5">
                  {recentNotifications.map((item) => (
                    <li key={item.id} className="truncate text-xs">
                      <a
                        href={item.link}
                        className="inline-flex items-center gap-1.5 font-medium text-primary underline-offset-4 hover:underline"
                        onClick={(event) => {
                          event.preventDefault()
                          onOpenNotification(item)
                        }}
                      >
                        <span
                          aria-hidden="true"
                          className={`size-1.5 shrink-0 rounded-full ${item.readAt ? 'bg-border' : 'bg-[var(--gold)]'}`}
                        />
                        <span className="truncate">{item.message}</span>
                      </a>
                    </li>
                  ))}
                </ul>
              )}
            </CardContent>
          </Card>
        </div>
      )}

      <div className="space-y-4">
        <h3 className="text-base font-semibold tracking-tight text-foreground">{t('runtime.start')}</h3>
        {entryPoints !== null && entryPoints.length > 0 && (
          <StartScreen
            entryPoints={entryPointKey ? entryPoints.filter((item) => item.key === entryPointKey) : entryPoints}
            theme={theme}
            onStart={onStart}
          />
        )}
        {message && (
          message.key === 'common.loading' ? (
            <Card>
              <CardContent className="space-y-3 pt-6" role="status" aria-live="polite">
                <p className="text-sm text-muted-foreground">{t(message.key)}</p>
                <Skeleton className="h-28 w-full" />
              </CardContent>
            </Card>
          ) : (
            <EmptyState
              icon={<CompassIcon className="size-6" aria-hidden="true" />}
              title={`${t(message.key)}${message.detail ? ` (${message.detail})` : ''}`}
              action={signIn ? (
                <Button asChild>
                  <a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}>
                    {t('common.signIn')}
                  </a>
                </Button>
              ) : undefined}
            />
          )
        )}
        {form && (
          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="text-sm font-semibold text-muted-foreground">{t('runtime.start')}</CardTitle>
            </CardHeader>
            <CardContent className="pt-5">
              <FormRenderer schema={form} theme={theme} lookups={lookups} />
            </CardContent>
          </Card>
        )}
      </div>
    </section>
  )
}

export default function RuntimeApp({ formKey = 'main' }: RuntimeAppProps) {
  const { t, locale } = useLocale()
  const [path, setPath] = useState(location.pathname)
  const [context, setContext] = useState<RuntimeContext | null>(null)
  const [contextMessage, setContextMessage] = useState<StringKey | null>(null)

  const [notifications, setNotifications] = useState<NotificationItem[]>([])
  const [notificationsMessage, setNotificationsMessage] = useState<StringKey | null>(null)
  const [pages, setPages] = useState<PageLink[]>([])
  const [navigation, setNavigation] = useState<{ theme: ThemeTokens | null; menu: MenuItem[] }>({
    theme: null,
    menu: [],
  })
  const [modeOverride, setModeOverride] = useState<'light' | 'dark' | null>(null)
  const [outageNotices, setOutageNotices] = useState<OutageNotice[]>([])

  // #111: global notices and this Application's notices; the server filters by host.
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/runtime/outage-notices', { credentials: 'same-origin' })
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body === 'object' && body !== null && 'notices' in body && Array.isArray(body.notices))
          setOutageNotices(body.notices.filter(isOutageNotice))
      } catch {
        // A failed notice fetch never blocks the Runtime shell.
      }
    })()
    return () => { active = false }
  }, [])

  // #105: the active Release's Theme and the Menu items the caller may open.
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/runtime/navigation', { credentials: 'same-origin' })
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body !== 'object' || body === null || !('theme' in body)) return
        const theme = (body as { theme?: Partial<ThemeTokens> | null }).theme
        const menu = (body as { menu?: unknown }).menu
        const validTheme = theme && typeof theme.primary === 'string' && typeof theme.layoutTemplate === 'string'
          ? (theme as ThemeTokens)
          : null
        setNavigation({
          theme: validTheme,
          menu: Array.isArray(menu) ? menu.filter(isMenuItem) : [],
        })
        setModeOverride(null)
      } catch {
        // Keep the default Theme and the empty menu when navigation cannot be loaded.
      }
    })()
    return () => { active = false }
  }, [])

  // #205: the nav lists only the Pages the caller may read; fetched once for this Application.
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/runtime/pages', { credentials: 'same-origin' })
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body !== 'object' || body === null || !('items' in body) || !Array.isArray(body.items)) return
        setPages(body.items.filter(isPageLink))
      } catch {
        // Navigation stays without Pages when the list cannot be loaded.
      }
    })()
    return () => { active = false }
  }, [])

  // #82: the shell fetches the bell's list; the component itself never fetches.
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(`/api/notifications?take=50&lang=${locale}`, {
          credentials: 'same-origin',
        })
        if (!active) return
        if (!response.ok) {
          if (response.status !== 401 && response.status !== 403) setNotificationsMessage('notifications.loadFailed')
          return
        }
        const items = readNotifications(await response.json())
        if (items) {
          setNotifications(items)
          setNotificationsMessage(null)
        }
      } catch {
        if (active) setNotificationsMessage('notifications.loadFailed')
      }
    })()
    return () => { active = false }
  }, [locale])

  const markNotificationRead = async (id: string) => {
    try {
      const token = await csrfToken()
      const response = await fetch(`/api/notifications/${encodeURIComponent(id)}/read`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': token },
      })
      if (response.ok) {
        setNotifications((items) => items.map((item) =>
          item.id === id ? { ...item, readAt: new Date().toISOString() } : item))
      }
    } catch {
      // Marking read is best effort; the next refresh shows the server's state.
    }
  }

  const openNotification = (item: NotificationItem) => {
    if (!item.readAt) void markNotificationRead(item.id)
    if (item.link.startsWith('/') && !item.link.startsWith('//')) {
      history.pushState(null, '', item.link)
      setPath(location.pathname)
    }
  }

  const [isAdmin, setIsAdmin] = useState(false)
  // #358: the Admin area lives on the platform domain only; the BFF names that origin.
  const [platformUrl, setPlatformUrl] = useState<string | null>(null)
  const [userName, setUserName] = useState<string | undefined>(undefined)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/api/runtime/context', { credentials: 'same-origin' })
        if (!active) return
        if (response.status === 401) { setContextMessage('runtime.signIn'); return }
        if (response.status === 403) { setContextMessage('runtime.noMembership'); return }
        if (!response.ok) return // the platform host: Home lists every Application's tasks
        const body: unknown = await response.json()
        if (typeof body === 'object' && body !== null && 'name' in body && typeof body.name === 'string')
          setContext(body as RuntimeContext)
      } catch {
        // A non-JSON answer is the platform host too; the header keeps the platform name.
      }
    })()
    return () => { active = false }
  }, [])

  // #215: the Admin nav and pages exist only for the egx-admins group (ADR-0015).
  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch('/bff/user', { credentials: 'same-origin' })
        const body: unknown = response.ok ? await response.json() : null
        const groups = typeof body === 'object' && body !== null && 'groups' in body && Array.isArray(body.groups)
          ? body.groups as unknown[]
          : []
        const origin = typeof body === 'object' && body !== null && 'platformUrl' in body
          && typeof body.platformUrl === 'string' ? body.platformUrl : null
        const displayName = typeof body === 'object' && body !== null
          ? ('name' in body && typeof body.name === 'string' && body.name.trim() !== '' ? body.name
            : 'username' in body && typeof body.username === 'string' && body.username.trim() !== '' ? body.username
              : undefined)
          : undefined
        if (active) {
          setIsAdmin(groups.includes('egx-admins'))
          setPlatformUrl(origin)
          setUserName(displayName)
        }
      } catch {
        // A guest stays outside the Admin area.
      }
    })()
    return () => { active = false }
  }, [])

  useEffect(() => {
    const onPop = () => setPath(location.pathname)
    window.addEventListener('popstate', onPop)
    return () => window.removeEventListener('popstate', onPop)
  }, [])

  const navigate = (to: string) => (event: { preventDefault: () => void }) => {
    event.preventDefault()
    if (location.pathname !== to) history.pushState(null, '', to)
    setPath(location.pathname)
  }

  const taskId = TASK_PATH.exec(path)?.[1]
  const record = RECORD_PATH.exec(path)
  const pageKey = PAGE_PATH.exec(path)?.[1]
  const entryPointKey = ENTRY_POINT_PATH.exec(path)?.[1]
  const screen = () => {
    if (path === '/' || path === '/runtime.html' || entryPointKey) {
      if (contextMessage) return (
        <section aria-live="polite" className="space-y-4">
          <Alert variant="destructive">
            <AlertDescription>{t(contextMessage)}</AlertDescription>
          </Alert>
          {contextMessage === 'runtime.signIn' && (
            <Button asChild>
              <a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}>
                {t('common.signIn')}
              </a>
            </Button>
          )}
        </section>
      )
      return (
        <div className="space-y-6">
          <StartSection
            formKey={formKey}
            theme={activeTheme}
            entryPointKey={entryPointKey ? decodeURIComponent(entryPointKey) : undefined}
            userName={userName}
            appTitle={appName}
            notifications={notifications}
            onNavigateTasks={navigate('/tasks')}
            onOpenNotification={openNotification}
          />
          {!entryPointKey && context?.partnerMode === 'partner' && <MyDisclosures />}
        </div>
      )
    }
    if (path === '/disclosures') return <MyDisclosures />
    if (path === '/privacy') return <PrivacyPage lang={locale} />
    const reportKey = REPORT_PATH.exec(path)?.[1]
    if (reportKey)
      return <ReportViewer key={reportKey} reportKey={decodeURIComponent(reportKey)} lang={locale} />
    if (pageKey) {
      const key = decodeURIComponent(pageKey)
      return <PageView key={key} pageKey={key} />
    }
    if (path === '/admin') return <AdminApp />
    if (path === '/admin/offboard') return <AdminOffboard />
    if (path === '/admin/audit') return <AuditScreen />
    if (path === '/admin/email-designer') return <EmailDesigner />
    if (path === '/admin/partners') return <AdminPartners />
    const partner = PARTNER_PATH.exec(path)
    if (partner) return <AdminPartnerUsers partnerId={decodeURIComponent(partner[1])} />
    const storageSwitch = STORAGE_SWITCH_PATH.exec(path)
    if (storageSwitch)
      return <AdminStorageSwitch applicationId={decodeURIComponent(storageSwitch[1])} entity={decodeURIComponent(storageSwitch[2])} />
    const releases = RELEASES_PATH.exec(path)
    if (releases) return <AdminReleases slug={decodeURIComponent(releases[1])} />
    const dataSources = DATA_SOURCES_PATH.exec(path)
    if (dataSources)
      return <DataSourcesScreen applicationId={decodeURIComponent(dataSources[1])} canManage={isAdmin} />
    const incidents = INCIDENTS_PATH.exec(path)
    if (incidents) return <IncidentsPage applicationSlug={decodeURIComponent(incidents[1])} />
    if (path === '/tasks')
      return (
        <TaskInbox
          applicationId={context?.applicationId}
          onOpenTask={(id) => {
            const href = `/tasks/${id}${context ? `?applicationId=${context.applicationId}` : ''}`
            history.pushState(null, '', href)
            setPath(location.pathname)
          }}
          onOpenRecord={(entity, id) => {
            history.pushState(null, '',
              `/records/${encodeURIComponent(entity)}/${encodeURIComponent(id)}`)
            setPath(location.pathname)
          }}
        />
      )
    if (path === '/delegations')
      return (
        <Delegation
          applicationId={context?.applicationId ?? ''}
          currentUserId={context?.userId ?? ''}
        />
      )
    if (path === '/account/tokens')
      return <TokensScreen canAdminister={isAdmin} />
    if (path === '/account/totp')
      return <TotpScreen userId={context?.userId} />
    if (taskId)
      return (
        <TaskScreen
          key={taskId}
          taskId={taskId}
          applicationId={context?.applicationId}
          theme={activeTheme}
          onReleased={() => { history.pushState(null, '', '/tasks'); setPath('/tasks') }}
        />
      )
    return <p role="alert">{t('error.notFound')}</p>
  }

  const activeTheme = navigation.theme ?? defaultTheme
  const effectiveMode = modeOverride ?? activeTheme.mode
  const localizedThemeName = navigation.theme
    ? (locale === 'ar'
      ? (navigation.theme.nameArabic || navigation.theme.nameEnglish)
      : (navigation.theme.nameEnglish || navigation.theme.nameArabic))
    : undefined
  const appName = context ? (localizedThemeName || context.name) : 'Genesis'
  const menuHasPages = navigation.menu.some((item) => item.path.startsWith('/runtime/pages/'))
  const workspaceGroup = t('runtime.nav.workspace')
  const platformGroup = t('runtime.nav.platform')
  return (
    <Shell
      template={activeTheme.layoutTemplate}
      // The platform domain has no Application: show the platform's name, not the fallback Theme's.
      appName={appName}
      showBrand={!context}
      brandWordmark="Genesis"
      brandHref="/"
      appSwitcher={isAdmin || context?.canDesign ? {
        current: 'workspace',
        workspaceHref: '/',
        studioHref: `${platformUrl ?? ''}/studio`,
      } : undefined}
      logo={context && navigation.theme ? navigation.theme.logo : undefined}
      mode={effectiveMode}
      theme={navigation.theme ?? undefined}
      syncDocumentTheme={Boolean(context && navigation.theme)}
      onModeToggle={() =>
        setModeOverride((current) => ((current ?? activeTheme.mode) === 'dark' ? 'light' : 'dark'))
      }
      menu={navigation.menu}
      mainLandmark={!pageKey}
      navHeader={menuHasPages ? undefined : <PageNav items={pages} />}
      onNavigate={navigate}
      navItems={[
        {
          href: '/',
          label: t('runtime.home'),
          icon: <HomeIcon />,
          group: workspaceGroup,
          current: path === '/' || path === '/runtime.html',
          onNavigate: navigate('/'),
        },
        {
          href: '/tasks',
          label: t('runtime.myTasks'),
          icon: <InboxIcon />,
          group: workspaceGroup,
          current: path === '/tasks' || path.startsWith('/tasks/'),
          onNavigate: navigate('/tasks'),
        },
        {
          href: '/delegations',
          label: t('runtime.delegations'),
          icon: <ArrowRightLeftIcon />,
          group: workspaceGroup,
          current: path === '/delegations',
          onNavigate: navigate('/delegations'),
        },
        {
          href: '/account/tokens',
          label: t('tokens.title'),
          icon: <KeyRoundIcon />,
          group: workspaceGroup,
          current: path === '/account/tokens',
          onNavigate: navigate('/account/tokens'),
        },
        {
          href: '/account/totp',
          label: t('totp.title'),
          icon: <ShieldCheckIcon />,
          group: workspaceGroup,
          current: path === '/account/totp',
          onNavigate: navigate('/account/totp'),
        },
        ...(context?.canInvoke
          ? [{
            href: `/api/runtime/${encodeURIComponent(context.slug)}/v${context.apiMajor ?? 1}/docs`,
            label: t('runtime.api'),
            icon: <FileCodeIcon />,
            group: workspaceGroup,
            newTab: true,
          }] : []),
        // #358: a top-level navigation to the platform domain, not a client route on this host.
        // Links follow the role: Studio for admins and for Creators/Reviewers, Administration for admins only.
        ...(isAdmin || context?.canDesign
          ? [{
            href: `${platformUrl ?? ''}/studio`,
            label: t('studio.shellTitle'),
            icon: <PenToolIcon />,
            group: platformGroup,
          }] : []),
        ...(isAdmin ? [{
          href: `${platformUrl ?? ''}/admin`,
          label: t('admin.title'),
          icon: <ShieldCheckIcon />,
          group: platformGroup,
        }] : []),
      ]}
      actions={(
        <>
          <NotificationsBell
            items={notifications}
            unreadCount={notifications.filter((item) => !item.readAt).length}
            onOpen={openNotification}
            onMarkRead={(id) => void markNotificationRead(id)}
          />
          {notificationsMessage && <p role="status" className="text-sm text-muted-foreground">{t(notificationsMessage)}</p>}
        </>
      )}
      userName={userName}
      footer={(
        <a
          href="/privacy"
          onClick={navigate('/privacy')}
          className="inline-flex min-h-8 items-center rounded-sm text-primary underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-ring"
        >
          {t('runtime.privacy')}
        </a>
      )}
    >
      <OutageBanner notices={outageNotices} />
      {record
        ? (
          <RecordPage
            entity={decodeURIComponent(record[1])}
            id={decodeURIComponent(record[2])}
            lang={locale}
          />
        )
        : screen()}
    </Shell>
  )
}
