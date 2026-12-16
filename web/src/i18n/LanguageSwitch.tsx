import { ChevronDownIcon, GlobeIcon } from 'lucide-react'
import { useLocale } from './LocaleProvider'
import type { Locale } from './strings'
import { cn } from '../ui/lib/utils'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuTrigger,
} from '../ui/components/dropdown-menu'

export interface LanguageSwitchProps { className?: string }

// Each language is written in its own script so it is findable whatever the current locale is.
const LANGUAGES: { value: Locale; short: string; name: string }[] = [
  { value: 'en', short: 'EN', name: 'English' },
  { value: 'ar', short: 'ع', name: 'العربية' },
]

export function LanguageSwitch({ className }: LanguageSwitchProps) {
  const { locale, t, setLocale } = useLocale()
  const current = LANGUAGES.find((language) => language.value === locale) ?? LANGUAGES[0]
  return (
    <DropdownMenu>
      <DropdownMenuTrigger
        title={t('common.language')}
        aria-label={`${t('common.language')}: ${current.short}`}
        className={cn(
          'inline-flex h-9 cursor-pointer items-center gap-1.5 rounded-full border border-[var(--control-border)] bg-background/80 ps-2.5 pe-2 text-xs font-semibold text-foreground shadow-[var(--shadow-xs)] outline-none',
          'transition-[border-color,background-color,box-shadow] duration-150 motion-reduce:transition-none',
          'hover:border-ring/60 hover:bg-accent/40 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
          'data-[state=open]:border-ring data-[state=open]:bg-accent/40 [&[data-state=open]>svg:last-child]:rotate-180',
          className,
        )}
      >
        <GlobeIcon className="size-3.5 shrink-0 text-primary" aria-hidden="true" />
        <span aria-hidden="true">{current.short}</span>
        <ChevronDownIcon
          className="size-3 shrink-0 text-muted-foreground transition-transform duration-150 motion-reduce:transition-none"
          aria-hidden="true"
        />
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" className="min-w-40">
        <DropdownMenuRadioGroup value={locale} onValueChange={(value) => setLocale(value as Locale)}>
          {LANGUAGES.map((language) => (
            <DropdownMenuRadioItem key={language.value} value={language.value} lang={language.value} className="gap-3">
              <span className="flex-1 font-medium">{language.name}</span>
              <span aria-hidden="true" className="text-xs text-muted-foreground">{language.short}</span>
            </DropdownMenuRadioItem>
          ))}
        </DropdownMenuRadioGroup>
      </DropdownMenuContent>
    </DropdownMenu>
  )
}
