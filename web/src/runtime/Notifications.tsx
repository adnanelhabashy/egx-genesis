// The Runtime header's notifications bell (#82): the shell fetches the list and passes it
// in. The component never fetches and never renders record data — only the server-rendered
// message and its relative, login-required link.
import { useEffect, useRef, useState } from 'react'
import { BellIcon, CheckIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { cn } from '../ui/lib/utils'

export type NotificationItem = {
  id: string
  kind: string
  message: string
  link: string
  createdAt: string
  readAt: string | null
}

export type NotificationsBellProps = {
  items: NotificationItem[]
  unreadCount: number
  onOpen: (item: NotificationItem) => void
  onMarkRead: (id: string) => void
}

export function NotificationsBell({ items, unreadCount, onOpen, onMarkRead }: NotificationsBellProps) {
  const { t } = useLocale()
  const [open, setOpen] = useState(false)
  const containerRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!open) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setOpen(false)
    }
    const onPointerDown = (event: PointerEvent) => {
      if (containerRef.current && !containerRef.current.contains(event.target as Node)) {
        setOpen(false)
      }
    }
    document.addEventListener('keydown', onKeyDown)
    document.addEventListener('pointerdown', onPointerDown)
    return () => {
      document.removeEventListener('keydown', onKeyDown)
      document.removeEventListener('pointerdown', onPointerDown)
    }
  }, [open])

  return (
    <div ref={containerRef} className="egx-notifications relative">
      <Button
        type="button"
        variant="ghost"
        size="icon-sm"
        aria-label={`${t('notifications.title')} (${unreadCount})`}
        aria-expanded={open}
        aria-controls="notifications-list"
        onClick={() => setOpen((current) => !current)}
        className="relative h-9 w-9 rounded-full border border-[var(--control-border)] bg-background/80 text-foreground hover:border-ring/60 hover:bg-accent/70"
      >
        <BellIcon className="size-4" aria-hidden="true" />
        {unreadCount > 0 && (
          <span
            aria-hidden="true"
            className="egx-tabular absolute -top-1 -end-1 inline-flex min-w-4 items-center justify-center rounded-full border border-background bg-[var(--gold)] px-1 text-[0.625rem] font-bold leading-4 text-white shadow-xs"
          >
            {unreadCount > 99 ? '99+' : unreadCount}
          </span>
        )}
      </Button>
      {open && (
        <div
          role="region"
          aria-label={t('notifications.title')}
          className="absolute end-0 top-full z-40 mt-2 w-84 max-w-[calc(100vw-2rem)] rounded-xl border border-border bg-popover p-2 text-popover-foreground shadow-[var(--shadow-elevated)]"
        >
          <div className="flex items-center justify-between border-b border-border px-2.5 pb-2 pt-1">
            <p className="text-xs font-semibold uppercase tracking-wider text-muted-foreground">
              {t('notifications.title')}
            </p>
            {unreadCount > 0 && (
              <Badge variant="gold" className="egx-tabular text-[0.6875rem]">
                {unreadCount}
              </Badge>
            )}
          </div>
          <ul id="notifications-list" className="mt-1.5 max-h-80 space-y-1 overflow-y-auto">
            {items.length === 0 && (
              <li className="px-3 py-6 text-center text-sm text-muted-foreground">
                {t('notifications.empty')}
              </li>
            )}
            {items.map((item) => {
              const unread = !item.readAt
              return (
                <li
                  key={item.id}
                  className={cn(
                    'rounded-lg px-2.5 py-2 transition-[background-color] duration-150',
                    unread ? 'bg-[var(--primary-soft)] hover:bg-accent/60' : 'hover:bg-muted/60',
                  )}
                >
                  <div className="flex items-start justify-between gap-2">
                    <div className="flex min-w-0 items-start gap-2">
                      <span
                        aria-hidden="true"
                        className={cn(
                          'mt-1.5 size-2 shrink-0 rounded-full',
                          unread ? 'bg-[var(--gold)]' : 'bg-transparent',
                        )}
                      />
                      <a
                        href={item.link}
                        className="text-sm font-medium text-foreground underline-offset-4 hover:text-primary hover:underline"
                        onClick={(event) => {
                          event.preventDefault()
                          setOpen(false)
                          onOpen(item)
                        }}
                      >
                        {item.message}
                      </a>
                    </div>
                    {unread && (
                      <Button
                        type="button"
                        size="xs"
                        variant="ghost"
                        onClick={() => onMarkRead(item.id)}
                        className="shrink-0 text-xs text-primary hover:text-primary"
                      >
                        <CheckIcon className="size-3" aria-hidden="true" />
                        <span>{t('notifications.markRead')}</span>
                      </Button>
                    )}
                  </div>
                </li>
              )
            })}
          </ul>
        </div>
      )}
    </div>
  )
}

export default NotificationsBell
