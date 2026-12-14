import { useState, type MouseEvent, type ReactNode } from 'react'
import { LogOutIcon, MenuIcon, UserIcon, XIcon } from 'lucide-react'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { useLocale } from '../i18n/LocaleProvider'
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

export type AppShellLayout = 'sidebar' | 'topbar' | 'portal'

export interface AppShellNavItem {
  href: string
  label: string
  current?: boolean
  onNavigate?: (event: MouseEvent<HTMLAnchorElement>) => void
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
  userName,
  onSignOut,
  footer,
  children,
}: AppShellProps) {
  const { locale, dir, t } = useLocale()
  const [menuOpen, setMenuOpen] = useState(false)

  const navLink = (item: AppShellNavItem) => (
    <li key={item.href}>
      <a
        href={item.href}
        aria-current={item.current ? 'page' : undefined}
        onClick={(event) => {
          setMenuOpen(false)
          item.onNavigate?.(event)
        }}
        className={cn(
          'flex min-h-10 items-center gap-2 rounded-md px-3 py-2 text-sm font-medium transition-colors',
          'outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50',
          item.current
            ? 'bg-accent text-accent-foreground'
            : 'text-sidebar-foreground hover:bg-accent/60 hover:text-accent-foreground',
        )}
      >
        {item.label}
      </a>
    </li>
  )

  return (
    <div dir={dir} lang={locale} className="egx-app min-h-screen bg-background text-foreground">
      <a
        href="#main-content"
        className="sr-only focus:not-sr-only focus:absolute focus:start-4 focus:top-4 focus:z-50 focus:rounded-md focus:bg-primary focus:px-4 focus:py-2 focus:text-primary-foreground"
      >
        {t('common.skipToContent')}
      </a>

      <header className="sticky top-0 z-30 flex min-h-14 items-center justify-between gap-3 border-b border-border bg-background/95 px-4 py-2 backdrop-blur md:px-6">
        <div className="flex min-w-0 items-center gap-3">
          <Button
            type="button"
            variant="outline"
            size="icon"
            className="md:hidden"
            aria-label={t('common.menu')}
            aria-expanded={menuOpen}
            aria-controls="app-navigation"
            onClick={() => setMenuOpen((open) => !open)}
          >
            {menuOpen ? <XIcon aria-hidden="true" /> : <MenuIcon aria-hidden="true" />}
          </Button>
          {logo}
          <h1 className="truncate text-lg font-semibold tracking-tight">{title}</h1>
        </div>

        <div className="flex shrink-0 items-center gap-2">
          {actions}
          <LanguageSwitch />
          {userName && (
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button type="button" variant="outline" size="sm" aria-label={t('common.userMenu')}>
                  <UserIcon aria-hidden="true" />
                  <span className="max-w-32 truncate">{userName}</span>
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end">
                <DropdownMenuLabel>{userName}</DropdownMenuLabel>
                <DropdownMenuSeparator />
                <DropdownMenuItem onSelect={() => void (onSignOut ?? signOut)()}>
                  <LogOutIcon aria-hidden="true" />
                  {t('runtime.signOut')}
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          )}
          <Button
            type="button"
            variant="outline"
            size="sm"
            onClick={() => void (onSignOut ?? signOut)()}
            className="max-sm:size-9 max-sm:px-0"
          >
            <LogOutIcon aria-hidden="true" />
            <span className="max-sm:sr-only">{t('runtime.signOut')}</span>
          </Button>
        </div>
      </header>

      <div data-layout={layout} className={layout === 'sidebar' ? 'flex flex-col md:flex-row' : 'flex flex-col'}>
        <nav
          id="app-navigation"
          aria-label={navLabel}
          className={cn(
            layout === 'sidebar'
              ? 'shrink-0 border-b border-border bg-sidebar p-4 md:block md:min-h-[calc(100vh-3.5rem)] md:w-64 md:border-b-0 md:border-e'
              : 'border-b border-border bg-sidebar px-4 py-2 md:block',
            menuOpen ? 'block' : 'hidden',
          )}
        >
          {navHeader}
          {navItems.length === 0 ? navEmpty : (
            <ul className={layout === 'sidebar' ? 'space-y-1' : 'flex flex-wrap items-center gap-1'}>
              {navItems.map(navLink)}
            </ul>
          )}
          {navFooter}
        </nav>

        {mainLandmark
          ? (
            <main id="main-content" tabIndex={-1} className="min-w-0 flex-1 p-4 outline-none md:p-6">
              <div className={cn('mx-auto w-full', layout === 'portal' ? 'max-w-3xl' : 'max-w-6xl')}>
                {children}
              </div>
            </main>
          )
          : (
            <div id="main-content" tabIndex={-1} className="min-w-0 flex-1 p-4 outline-none md:p-6">
              <div className={cn('mx-auto w-full', layout === 'portal' ? 'max-w-3xl' : 'max-w-6xl')}>
                {children}
              </div>
            </div>
          )}
      </div>

      {footer && (
        <footer className="border-t border-border px-4 py-3 text-sm text-muted-foreground md:px-6">
          {footer}
        </footer>
      )}
    </div>
  )
}
