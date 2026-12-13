// The Runtime header's notifications bell (#82): the shell fetches the list and passes it
// in. The component never fetches and never renders record data — only the server-rendered
// message and its relative, login-required link.
import { useState } from 'react'
import { useLocale } from '../i18n/LocaleProvider'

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
    <div className="egx-notifications">
      <button
        type="button"
        aria-label={`${t('notifications.title')} (${unreadCount})`}
        aria-expanded={open}
        aria-controls="notifications-list"
        onClick={() => setOpen((current) => !current)}
      >
        {t('notifications.title')}
        {unreadCount > 0 && <span aria-hidden="true"> {unreadCount}</span>}
      </button>
      {open && (
        <ul id="notifications-list">
          {items.length === 0 && <li>{t('notifications.empty')}</li>}
          {items.map((item) => (
            <li key={item.id}>
              <a
                href={item.link}
                onClick={(event) => {
                  event.preventDefault()
                  onOpen(item)
                }}
              >
                {item.message}
              </a>
              {!item.readAt && (
                <button type="button" onClick={() => onMarkRead(item.id)}>
                  {t('notifications.markRead')}
                </button>
              )}
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}

export default NotificationsBell
