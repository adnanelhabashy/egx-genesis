import { useLocale } from '../i18n/LocaleProvider'

export interface PageLink {
  key: string
  title: string
  order: number
  path?: string
}

export interface PageNavProps {
  items: PageLink[]
}

export default function PageNav({ items }: PageNavProps) {
  const { t } = useLocale()
  if (items.length === 0) return null
  return (
    <div className="mb-4">
      <h2 className="mb-2 px-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
        {t('runtime.pages')}
      </h2>
      <ul className="space-y-1">
        {items.map((item) => (
          <li key={item.key}>
            <a
              href={item.path ?? `/pages/${encodeURIComponent(item.key)}`}
              className="flex min-h-10 items-center gap-2 rounded-md px-3 py-2 text-sm font-medium text-sidebar-foreground transition-colors outline-none hover:bg-accent/60 hover:text-accent-foreground focus-visible:ring-[3px] focus-visible:ring-ring/50"
            >
              {item.title}
            </a>
          </li>
        ))}
      </ul>
    </div>
  )
}
