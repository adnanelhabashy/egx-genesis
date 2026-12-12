import { useLocale } from './LocaleProvider'
import type { Locale } from './strings'

export interface LanguageSwitchProps { className?: string }

export function LanguageSwitch({ className }: LanguageSwitchProps) {
  const { locale, t, setLocale } = useLocale()
  return (
    <label className={className}>
      {t('common.language')}{' '}
      <select value={locale} onChange={(event) => setLocale(event.target.value as Locale)}>
        <option value="ar">العربية</option>
        <option value="en">English</option>
      </select>
    </label>
  )
}
