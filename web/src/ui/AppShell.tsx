import { Fragment, useEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import {
  LogOutIcon,
  MenuIcon,
  PanelLeftCloseIcon,
  PanelLeftOpenIcon,
  UserIcon,
  XIcon,
} from 'lucide-react'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { useLocale } from '../i18n/LocaleProvider'
import { GenesisMark, GenesisPatternBackdrop } from './GenesisMark'
import { ThemeToggle } from './ThemeToggle'
import type { ResolvedTheme } from './theme'
import { Button } from './components/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from './components/dropdown-menu'
import { cn } from './lib/utils'
import { signOut } from './signOut'
import { userInitials } from './userInitials'

export type AppShellLayout = 'sidebar' | 'topbar' | 'portal'

export interface AppShellNavItem {
  href: string
  label: string
  icon?: ReactNode
  group?: string
  current?: boolean
  newTab?: boolean
  onNavigate?: (event: MouseEvent<HTMLAnchorElement>) => void
}

export interface AppShellSwitcher {
  current: 'workspace' | 'studio'
  workspaceHref: string
  studioHref: string
}

export interface AppShellProps {
  title: string
  navLabel: string
  navItems: AppShellNavItem[]
  navHeader?: ReactNode
  navEmpty?: ReactNode
  navFooter?: ReactNode
  actions?: ReactNode
  /** False when the screen itself renders the single `<main>` landmark (#205 Pages). */
  mainLandmark?: boolean
  /** Application Layout Template (#105); defaults to the sidebar frame. */
  layout?: AppShellLayout
  logo?: ReactNode
  /** False inside an Application: the header shows only the Application's name. */
  showBrand?: boolean
  brandWordmark?: string
  brandHref?: string
  appSwitcher?: AppShellSwitcher
  themeMode?: ResolvedTheme
  onThemeToggle?: () => void
  userName?: string
  onSignOut?: () => void
  footer?: ReactNode
  children: ReactNode
}

export default function AppShell({
  title,
  navLabel,
  navItems,
  navHeader,
  navEmpty,
  navFooter,
  actions,
  mainLandmark = true,
  layout = 'sidebar',
  logo,
  showBrand = true,
  brandWordmark,
  brandHref,
  appSwitcher,
  themeMode,
  onThemeToggle,
  userName,
  onSignOut,
  footer,
  children,
}: AppShellProps) {
  const { locale, dir, t } = useLocale()
  const [menuOpen, setMenuOpen] = useState(false)
  const [sidebarCollapsed, setSidebarCollapsed] = useState(false)
  const menuButtonRef = useRef<HTMLButtonElement>(null)
  const navRef = useRef<HTMLElement>(null)
  const wasOpenRef = useRef(false)

  useEffect(() => {
    if (!menuOpen) {
      if (wasOpenRef.current) {
        wasOpenRef.current = false
        menuButtonRef.current?.focus()
      }
      return
    }
    wasOpenRef.current = true
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault()
        setMenuOpen(false)
        return
      }
      if (event.key === 'Tab' && navRef.current) {
        const focusables = Array.from(
          navRef.current.querySelectorAll<HTMLElement>(
            'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])',
          ),
        ).filter((el) => !el.hasAttribute('disabled'))
        if (focusables.length === 0) return
        const first = focusables[0]
        const last = focusables[focusables.length - 1]
        if (event.shiftKey && document.activeElement === first) {
          event.preventDefault()
          last.focus()
        } else if (!event.shiftKey && document.activeElement === last) {
          event.preventDefault()
          first.focus()
        }
      }
    }
    document.addEventListener('keydown', onKeyDown)
    return () => document.removeEventListener('keydown', onKeyDown)
  }, [menuOpen])

  const hasSeparateWordmark = Boolean(brandWordmark && brandWordmark !== title)

  const brandBlock = (
    <div className="flex min-w-0 items-center gap-2.5">
      {showBrand && (brandHref ? (
        <a
          href={brandHref}
          aria-label={brandWordmark ?? title}
          className="inline-flex shrink-0 items-center gap-2 rounded-lg outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
        >
          <GenesisMark className="size-8" />
          {hasSeparateWordmark && (
            <span className="egx-brand hidden text-sm font-bold tracking-tight text-inherit sm:inline">
              {brandWordmark}
            </span>
          )}
        </a>
      ) : (
        <span className="inline-flex shrink-0 items-center gap-2">
          <GenesisMark className="size-8" />
          {hasSeparateWordmark && (
            <span className="egx-brand hidden text-sm font-bold tracking-tight text-inherit sm:inline">
              {brandWordmark}
            </span>
          )}
        </span>
      ))}
      {showBrand && hasSeparateWordmark && (
        <span aria-hidden="true" className="hidden h-4 w-px bg-current/20 sm:inline-block" />
      )}
      {logo}
      <h1 className="truncate text-base font-semibold tracking-tight text-inherit sm:text-lg">
        {title}
      </h1>
    </div>
  )

  const renderNavItems = () => {
    let previousGroup: string | undefined
    return navItems.map((item) => {
      const showGroup = layout === 'sidebar' && !sidebarCollapsed && item.group && item.group !== previousGroup
      previousGroup = item.group
      return (
        <Fragment key={item.href}>
          {showGroup && (
            <li
              className="px-3 pb-1 pt-3 text-[0.6875rem] font-semibold uppercase tracking-wider text-muted-foreground first:pt-1"
            >
              {item.group}
            </li>
          )}
          <li>
            <a
              href={item.href}
              aria-current={item.current ? 'page' : undefined}
              title={sidebarCollapsed ? item.label : undefined}
              target={item.newTab ? '_blank' : undefined}
              rel={item.newTab ? 'noopener noreferrer' : undefined}
              onClick={(event) => {
                setMenuOpen(false)
                item.onNavigate?.(event)
              }}
              className={cn(
                'group relative flex min-h-10 items-center gap-2.5 rounded-lg px-3 py-2 text-sm font-medium',
                'transition-[background-color,color,box-shadow] duration-150',
                'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
                layout === 'sidebar' && sidebarCollapsed && 'md:justify-center md:px-2',
                item.current
                  ? 'bg-[var(--primary-soft)] font-semibold text-primary shadow-[inset_0_0_0_1px_var(--primary-border)]'
                  : 'text-sidebar-foreground hover:bg-accent/70 hover:text-accent-foreground',
              )}
            >
              {layout === 'sidebar' && item.current && (
                <span
                  aria-hidden="true"
                  className="absolute inset-y-1.5 start-0 w-[3px] rounded-full bg-primary"
                />
              )}
              {item.icon && (
                <span
                  aria-hidden="true"
                  className={cn(
                    'shrink-0 transition-colors duration-150 [&_svg]:size-5',
                    item.current ? 'text-primary' : 'text-muted-foreground group-hover:text-accent-foreground',
                  )}
                >
                  {item.icon}
                </span>
              )}
              <span className={cn('truncate', layout === 'sidebar' && sidebarCollapsed && 'md:sr-only')}>
                {item.label}
              </span>
            </a>
          </li>
        </Fragment>
      )
    })
  }

  return (
    <div dir={dir} lang={locale} className="egx-app relative flex min-h-screen flex-col bg-background text-foreground">
      <GenesisPatternBackdrop />

      <a
        href="#main-content"
        className="sr-only focus:not-sr-only focus:fixed focus:start-4 focus:top-4 focus:z-50 focus:rounded-lg focus:bg-primary focus:px-4 focus:py-2 focus:text-sm focus:font-medium focus:text-primary-foreground focus:shadow-lg"
      >
        {t('common.skipToContent')}
      </a>

      <header className="sticky top-0 z-30 flex min-h-15 items-center justify-between gap-3 border-b border-[var(--header-border,var(--border))] bg-[var(--header-bg)] px-4 py-2 text-[var(--header-fg,var(--foreground))] shadow-[var(--shadow-xs)] backdrop-blur-md md:px-6">
        <div className="flex min-w-0 items-center gap-3">
          <Button
            ref={menuButtonRef}
            type="button"
            variant="ghost"
            size="icon-sm"
            className="h-9 w-9 border border-[var(--control-border)] bg-background/90 text-foreground md:hidden"
            aria-label={t('common.menu')}
            aria-expanded={menuOpen}
            aria-controls="app-navigation"
            onClick={() => setMenuOpen((open) => !open)}
          >
            {menuOpen ? <XIcon className="size-4" aria-hidden="true" /> : <MenuIcon className="size-4" aria-hidden="true" />}
          </Button>
          {brandBlock}
          {appSwitcher && (
            <div
              role="group"
              aria-label={t('common.appSwitcher')}
              className="hidden items-center rounded-full border border-[var(--header-control-border,var(--border))] bg-[var(--header-control-bg,var(--muted))] p-0.5 text-xs font-medium lg:inline-flex"
            >
              <a
                href={appSwitcher.workspaceHref}
                aria-current={appSwitcher.current === 'workspace' ? 'true' : undefined}
                className={cn(
                  'rounded-full px-2.5 py-1 transition-[background-color,color,box-shadow] duration-150',
                  appSwitcher.current === 'workspace'
                    ? 'bg-card text-foreground shadow-xs'
                    : 'text-[var(--header-muted,var(--muted-foreground))] hover:text-[var(--header-fg,var(--foreground))]',
                )}
              >
                {t('common.workspace')}
              </a>
              <a
                href={appSwitcher.studioHref}
                aria-current={appSwitcher.current === 'studio' ? 'true' : undefined}
                className={cn(
                  'rounded-full px-2.5 py-1 transition-[background-color,color,box-shadow] duration-150',
                  appSwitcher.current === 'studio'
                    ? 'bg-card text-foreground shadow-xs'
                    : 'text-[var(--header-muted,var(--muted-foreground))] hover:text-[var(--header-fg,var(--foreground))]',
                )}
              >
                {t('studio.shellTitle')}
              </a>
            </div>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-2">
          {actions}
          <ThemeToggle controlledMode={themeMode} onToggleControlled={onThemeToggle} />
          <LanguageSwitch />
          {userName ? (
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  aria-label={t('common.userMenu')}
                  className="h-9 gap-2 rounded-full border border-[var(--control-border)] bg-background/80 ps-1.5 pe-2.5 hover:border-ring/60 hover:bg-accent/60"
                >
                  <span
                    aria-hidden="true"
                    className="flex size-6 items-center justify-center rounded-full bg-[var(--primary-soft)] text-xs font-bold text-primary ring-1 ring-[var(--primary-border)]"
                  >
                    {userInitials(userName)}
                  </span>
                  <span className="max-w-28 truncate text-xs font-medium max-sm:hidden">{userName}</span>
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" className="min-w-48">
                <DropdownMenuLabel className="flex items-center gap-2.5 py-2">
                  <span
                    aria-hidden="true"
                    className="flex size-8 shrink-0 items-center justify-center rounded-full bg-[var(--primary-soft)] text-xs font-bold text-primary ring-1 ring-[var(--primary-border)]"
                  >
                    {userInitials(userName)}
                  </span>
                  <span className="truncate font-semibold text-foreground">{userName}</span>
                </DropdownMenuLabel>
                <DropdownMenuSeparator />
                <DropdownMenuItem asChild>
                  <a href="/">
                    <UserIcon className="size-4" aria-hidden="true" />
                    <span>{t('common.profile')}</span>
                  </a>
                </DropdownMenuItem>
                <DropdownMenuItem onSelect={() => void (onSignOut ?? signOut)()}>
                  <LogOutIcon className="size-4" aria-hidden="true" />
                  <span>{t('runtime.signOut')}</span>
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          ) : (
            <Button
              type="button"
              variant="ghost"
              size="sm"
              onClick={() => void (onSignOut ?? signOut)()}
              className="h-9 rounded-full border border-[var(--control-border)] bg-background/80 max-sm:size-9 max-sm:px-0"
            >
              <LogOutIcon className="size-4" aria-hidden="true" />
              <span className="max-sm:sr-only">{t('runtime.signOut')}</span>
            </Button>
          )}
        </div>
      </header>

      <div
        data-layout={layout}
        className={cn(
          'relative z-10 flex-1',
          layout === 'sidebar' ? 'flex flex-col md:flex-row' : 'flex flex-col',
          // Over the sticky header while the phone menu is open.
          menuOpen && 'max-md:z-40',
        )}
      >
        {/* Inside this container, or its stacking order would put the menu below the layer (#553). */}
        {menuOpen && (
          <div
            aria-hidden="true"
            onClick={() => setMenuOpen(false)}
            className="fixed inset-0 z-40 bg-slate-950/50 backdrop-blur-[2px] md:hidden"
          />
        )}
        <nav
          ref={navRef}
          id="app-navigation"
          aria-label={navLabel}
          className={cn(
            layout === 'sidebar'
              ? cn(
                'shrink-0 border-b border-border bg-sidebar/95 backdrop-blur-md transition-[width] duration-150 ease-out md:sticky md:top-[3.75rem] md:flex md:h-[calc(100dvh-3.75rem)] md:flex-col md:self-start md:overflow-clip md:border-b-0 md:border-e',
                sidebarCollapsed ? 'md:w-[4.5rem] md:p-2.5' : 'md:w-64 md:p-4',
                'p-4',
              )
              : 'border-b border-border bg-sidebar/95 px-4 py-2 backdrop-blur-md md:block',
            menuOpen
              ? 'block max-md:fixed max-md:inset-y-0 max-md:start-0 max-md:z-50 max-md:w-72 max-md:overflow-y-auto max-md:shadow-2xl'
              : 'hidden',
          )}
        >
          {menuOpen && (
            <div className="mb-3 flex items-center justify-between border-b border-border pb-3 md:hidden">
              <div className="flex min-w-0 items-center gap-2">
                {showBrand ? <GenesisMark className="size-7" /> : logo}
                <span className={cn('truncate text-sm font-bold text-foreground', showBrand && 'egx-brand')}>
                  {showBrand ? (brandWordmark ?? title) : title}
                </span>
              </div>
              <Button
                type="button"
                variant="ghost"
                size="icon-sm"
                aria-label={t('common.closeMenu')}
                onClick={() => setMenuOpen(false)}
              >
                <XIcon className="size-4" aria-hidden="true" />
              </Button>
            </div>
          )}

          {!(layout === 'sidebar' && sidebarCollapsed) && navHeader}

          {navItems.length === 0 ? (
            !(layout === 'sidebar' && sidebarCollapsed) && navEmpty
          ) : (
            <ul className={layout === 'sidebar' ? 'min-h-0 flex-1 space-y-1 overflow-y-auto overscroll-contain pe-0.5' : 'flex flex-wrap items-center gap-1'}>
              {renderNavItems()}
            </ul>
          )}

          {!(layout === 'sidebar' && sidebarCollapsed) && navFooter}

          {layout === 'sidebar' && (
            <div className="mt-4 hidden border-t border-border pt-3 md:flex md:justify-end">
              <Button
                type="button"
                variant="ghost"
                size="icon-sm"
                aria-label={sidebarCollapsed ? t('common.expandSidebar') : t('common.collapseSidebar')}
                aria-expanded={!sidebarCollapsed}
                onClick={() => setSidebarCollapsed((c) => !c)}
                className="text-muted-foreground hover:text-foreground"
              >
                {sidebarCollapsed ? (
                  <PanelLeftOpenIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
                ) : (
                  <PanelLeftCloseIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
                )}
              </Button>
            </div>
          )}
        </nav>

        {mainLandmark ? (
          <main id="main-content" tabIndex={-1} className="min-w-0 flex-1 px-4 py-6 outline-none md:px-8 md:py-8">
            <div className={cn('mx-auto w-full', layout === 'portal' ? 'max-w-5xl' : 'max-w-6xl')}>
              {children}
            </div>
          </main>
        ) : (
          <div id="main-content" tabIndex={-1} className="min-w-0 flex-1 px-4 py-6 outline-none md:px-8 md:py-8">
            <div className={cn('mx-auto w-full', layout === 'portal' ? 'max-w-5xl' : 'max-w-6xl')}>
              {children}
            </div>
          </div>
        )}
      </div>

      {footer && (
        <footer className="relative z-10 border-t border-border bg-card/70 px-4 py-3 text-sm text-muted-foreground backdrop-blur-sm md:px-8">
          <div className="mx-auto flex w-full max-w-6xl items-center justify-between gap-4">
            {footer}
          </div>
        </footer>
      )}
    </div>
  )
}
