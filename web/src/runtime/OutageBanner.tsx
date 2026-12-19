import { formatDate } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'

export type OutageNotice = { id: string; startsAt: string; endsAt: string; reason: string }

export default function OutageBanner({ notices }: { notices: OutageNotice[] }) {
  const { locale, t } = useLocale()
  if (notices.length === 0) return null
  return (
    <section
      role="status"
      aria-live="polite"
      className="egx-outage mb-4 rounded-xl border border-[var(--warning-border)] bg-[var(--warning-soft)] px-4 py-3.5 text-sm text-[var(--warning-fg)] shadow-[var(--shadow-xs)]"
    >
      <h2 className="mb-1 font-semibold tracking-tight">{t('outage.title')}</h2>
      {notices.map((notice) => (
        <p key={notice.id} className="leading-relaxed">
          {notice.reason} — {formatDate(locale, notice.startsAt)} {t('outage.to')} {formatDate(locale, notice.endsAt)}
        </p>
      ))}
    </section>
  )
}
