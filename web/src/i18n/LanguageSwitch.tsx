import { useLocale } from './LocaleProvider'
import type { Locale } from './strings'
import { cn } from '../ui/lib/utils'

export interface LanguageSwitchProps { className?: string }

export function LanguageSwitch({ className }: LanguageSwitchProps) {
  const { locale, t, setLocale } = useLocale()
  return (
    <label className="inline-flex items-center gap-2 text-sm font-medium">
      <span>{t('common.language')}</span>
      <select
        value={locale}
        onChange={(event) => setLocale(event.target.value as Locale)}
        className={cn(
          'h-9 rounded-md border border-input bg-background px-2 text-sm text-foreground shadow-xs',
          'outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50',
          className,
        )}
      >
        <option value="ar">العربية</option>
        <option value="en">English</option>
      </select>
    </label>
  )
}
