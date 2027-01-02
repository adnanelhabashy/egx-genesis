import { useEffect, type ReactNode } from 'react'
import {
  resolveThemeTokens,
  shellVariables,
  type LayoutTemplate,
  type ThemeTokens,
} from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import AppShell, { type AppShellNavItem, type AppShellSwitcher } from '../ui/AppShell'
import { initTheme } from '../ui/theme'
import PageNav from './PageNav'

export interface MenuItem {
  key: string
  label: { ar: string; en: string }
  path: string
}

export interface ShellProps {
  template: LayoutTemplate
  appName: string
  logo?: { contentType: string; base64: string }
  mode: 'light' | 'dark'
  theme?: ThemeTokens
  syncDocumentTheme?: boolean
  onModeToggle?: () => void
  menu: MenuItem[]
  children: ReactNode
  navItems?: AppShellNavItem[]
  navHeader?: ReactNode
  actions?: ReactNode
  footer?: ReactNode
  userName?: string
  showBrand?: boolean
  brandWordmark?: string
  brandHref?: string
  appSwitcher?: AppShellSwitcher
  mainLandmark?: boolean
  onNavigate?: (path: string) => (event: { preventDefault: () => void }) => void
}

export default function Shell({
  template,
  appName,
  logo,
  mode,
  theme,
  syncDocumentTheme = false,
  onModeToggle,
  menu,
  children,
  navItems = [],
  navHeader,
  actions,
  footer,
  userName,
  showBrand,
  brandWordmark,
  brandHref,
  appSwitcher,
  mainLandmark = true,
  onNavigate,
}: ShellProps) {
  const { locale, t } = useLocale()
  const resolved = theme ? resolveThemeTokens(theme) : null
  const vars = theme ? shellVariables(theme, mode) : undefined

  // Sync the Application Theme onto <html> so Radix portals (Select, DropdownMenu, Dialog)
  // and document canvas match the Application's mode and tokens regardless of OS dark mode.
  useEffect(() => {
    if (!syncDocumentTheme || !vars) return
    const root = document.documentElement
    const appliedKeys: string[] = []
    root.classList.toggle('dark', mode === 'dark')
    root.style.colorScheme = mode
    for (const [key, value] of Object.entries(vars)) {
      if (key.startsWith('--') && typeof value === 'string') {
        root.style.setProperty(key, value)
        appliedKeys.push(key)
      }
    }
    if (resolved) root.dataset.density = resolved.density
    return () => {
      for (const key of appliedKeys) root.style.removeProperty(key)
      delete root.dataset.density
      initTheme()
    }
  }, [syncDocumentTheme, mode, vars, resolved])

  const isPage = (item: MenuItem) => item.path.startsWith('/runtime/pages/')
  const pageLinks = menu.filter(isPage).map((item, index) => ({
    key: item.key,
    title: item.label,
    order: index,
    path: item.path,
  }))
  const menuNavItems: AppShellNavItem[] = menu.filter((item) => !isPage(item)).map((item) => ({
    href: item.path,
    label: item.label[locale],
    onNavigate: onNavigate?.(item.path),
  }))

  const logoElement = logo && logo.base64 && logo.contentType ? (
    <img
      src={`data:${logo.contentType};base64,${logo.base64}`}
      alt=""
      className="size-8 shrink-0 rounded-md border border-[var(--header-border,var(--border))] bg-background object-contain p-0.5"
    />
  ) : undefined

  return (
    <div
      data-shell={template}
      data-density={resolved?.density}
      data-elevation={resolved?.elevation}
      data-header-style={resolved?.headerStyle}
      className={mode === 'dark' ? 'dark' : undefined}
      style={vars}
    >
      <AppShell
        layout={template}
        title={appName}
        showBrand={showBrand}
        brandWordmark={brandWordmark}
        brandHref={brandHref}
        appSwitcher={appSwitcher}
        themeMode={theme ? mode : undefined}
        onThemeToggle={theme ? onModeToggle : undefined}
        logo={logoElement}
        navLabel={t('common.menu')}
        navItems={[...menuNavItems, ...navItems]}
        navHeader={navHeader ?? (pageLinks.length > 0 ? <PageNav items={pageLinks} horizontal={template !== 'sidebar'} /> : undefined)}
        actions={actions}
        footer={footer}
        userName={userName}
        mainLandmark={mainLandmark}
      >
        {children}
      </AppShell>
    </div>
  )
}
