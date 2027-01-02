import { FileTextIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { cn } from '../ui/lib/utils'

export interface PageLink {
  key: string
  title: { ar: string; en: string }
  order: number
  path?: string
}

export interface PageNavProps {
  items: PageLink[]
  /** Side by side from the tablet width up, for the top bar layouts; the phone menu stays a list. */
  horizontal?: boolean
}

export default function PageNav({ items, horizontal = false }: PageNavProps) {
  const { t, locale } = useLocale()
  if (items.length === 0) return null
  return (
    <div className={cn('mb-4 border-b border-border pb-3', horizontal && 'md:mb-1 md:flex md:items-center md:gap-2 md:border-b-0 md:pb-0')}>
      <h2 className={cn('mb-1.5 px-3 text-[0.6875rem] font-semibold uppercase tracking-wider text-muted-foreground', horizontal && 'md:mb-0 md:shrink-0')}>
        {t('runtime.pages')}
      </h2>
      <ul className={cn('space-y-1', horizontal && 'md:flex md:flex-wrap md:items-center md:gap-1 md:space-y-0')}>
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
