import type { ReactNode } from 'react'
import type { LayoutTemplate } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import AppShell, { type AppShellNavItem } from '../ui/AppShell'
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
  menu: MenuItem[]
  children: ReactNode
  navItems?: AppShellNavItem[]
  navHeader?: ReactNode
  actions?: ReactNode
  footer?: ReactNode
  userName?: string
  mainLandmark?: boolean
  onNavigate?: (path: string) => (event: { preventDefault: () => void }) => void
}

export default function Shell({
  template,
  appName,
  logo,
  mode,
  menu,
  children,
  navItems = [],
  navHeader,
  actions,
  footer,
  userName,
  mainLandmark = true,
  onNavigate,
}: ShellProps) {
  const { locale, t } = useLocale()
  const isPage = (item: MenuItem) => item.path.startsWith('/runtime/pages/')
  const pageLinks = menu.filter(isPage).map((item, index) => ({
    key: item.key,
    title: item.label[locale],
    order: index,
    path: item.path,
  }))
  const menuNavItems: AppShellNavItem[] = menu.filter((item) => !isPage(item)).map((item) => ({
    href: item.path,
    label: item.label[locale],
    onNavigate: onNavigate?.(item.path),
  }))

  return (
    <div data-shell={template} className={mode === 'dark' ? 'dark' : undefined}>
      <AppShell
        layout={template}
        title={appName}
        logo={logo && (
          <img
            src={`data:${logo.contentType};base64,${logo.base64}`}
            alt=""
            className="size-8 shrink-0 rounded-md object-contain"
          />
        )}
        navLabel={t('common.menu')}
        navItems={[...menuNavItems, ...navItems]}
        navHeader={navHeader ?? (pageLinks.length > 0 ? <PageNav items={pageLinks} /> : undefined)}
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
