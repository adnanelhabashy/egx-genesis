import { FileTextIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'

export interface PageLink {
  key: string
  title: { ar: string; en: string }
  order: number
  path?: string
}

export interface PageNavProps {
  items: PageLink[]
}

export default function PageNav({ items }: PageNavProps) {
  const { t, locale } = useLocale()
  if (items.length === 0) return null
  return (
    <div className="mb-4 border-b border-border pb-3">
      <h2 className="mb-1.5 px-3 text-[0.6875rem] font-semibold uppercase tracking-wider text-muted-foreground">
        {t('runtime.pages')}
      </h2>
      <ul className="space-y-1">
        {items.map((item) => (
          <li key={item.key}>
            <a
              href={item.path ?? `/pages/${encodeURIComponent(item.key)}`}
              className="group flex min-h-10 items-center gap-2.5 rounded-lg px-3 py-2 text-sm font-medium text-sidebar-foreground transition-[background-color,color] duration-150 outline-none hover:bg-accent/70 hover:text-accent-foreground focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
            >
              <FileTextIcon className="size-4 shrink-0 text-muted-foreground transition-colors group-hover:text-accent-foreground" aria-hidden="true" />
              <span className="truncate">{item.title[locale]}</span>
            </a>
          </li>
        ))}
      </ul>
    </div>
  )
}
