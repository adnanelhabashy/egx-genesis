// The Runtime header's notifications bell (#82): the shell fetches the list and passes it
// in. The component never fetches and never renders record data — only the server-rendered
// message and its relative, login-required link.
import { useState } from 'react'
import { BellIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'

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

  return (
    <div className="egx-notifications relative">
      <Button
        type="button"
        variant="outline"
        size="sm"
        aria-label={`${t('notifications.title')} (${unreadCount})`}
        aria-expanded={open}
        aria-controls="notifications-list"
        onClick={() => setOpen((current) => !current)}
        className="max-sm:size-9 max-sm:px-0"
      >
        <BellIcon aria-hidden="true" />
        <span className="max-sm:sr-only">{t('notifications.title')}</span>
        {unreadCount > 0 && (
          <Badge variant="destructive" className="px-1.5 py-0 text-[0.65rem] leading-4" aria-hidden="true">
            {unreadCount}
          </Badge>
        )}
      </Button>
      {open && (
        <div className="absolute end-0 top-full z-40 mt-2 w-80 max-w-[calc(100vw-2rem)] rounded-lg border border-border bg-popover p-2 text-popover-foreground shadow-lg">
          <p className="border-b border-border px-2 pb-2 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
            {t('notifications.title')}
          </p>
          <ul id="notifications-list" className="mt-1 max-h-80 space-y-1 overflow-y-auto">
            {items.length === 0 && <li className="px-2 py-3 text-sm text-muted-foreground">{t('notifications.empty')}</li>}
            {items.map((item) => (
              <li key={item.id} className="rounded-md px-2 py-2 hover:bg-accent/50">
                <div className="flex items-start justify-between gap-2">
                  <a
                    href={item.link}
                    className="text-sm font-medium text-primary underline-offset-4 hover:underline"
                    onClick={(event) => {
                      event.preventDefault()
                      setOpen(false)
                      onOpen(item)
                    }}
                  >
                    {item.message}
                  </a>
                  {!item.readAt && (
                    <Button type="button" size="xs" variant="ghost" onClick={() => onMarkRead(item.id)}>
                      {t('notifications.markRead')}
                    </Button>
                  )}
                </div>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  )
}

export default NotificationsBell
