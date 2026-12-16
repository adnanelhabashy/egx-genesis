import { useEffect, useState } from 'react'
import { MonitorIcon, MoonIcon, SunIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Button } from './components/button'
import {
  type ResolvedTheme,
  type ThemePreference,
  applyTheme,
  getStoredTheme,
  nextTheme,
  setStoredTheme,
  subscribeSystemTheme,
} from './theme'

const THEME_LABEL_KEYS: Record<ThemePreference, StringKey> = {
  system: 'common.theme.system',
  light: 'common.theme.light',
  dark: 'common.theme.dark',
}

export interface ThemeToggleProps {
  /** When inside a themed Application, controls the app's preview mode without altering platform preference. */
  controlledMode?: ResolvedTheme
  onToggleControlled?: () => void
}

export function ThemeToggle({ controlledMode, onToggleControlled }: ThemeToggleProps = {}) {
  const { t } = useLocale()
  const [preference, setPreference] = useState<ThemePreference>(() => getStoredTheme())

  useEffect(() => {
    if (controlledMode !== undefined) return
    applyTheme(preference)
    if (preference !== 'system') return
    return subscribeSystemTheme(() => applyTheme('system'))
  }, [preference, controlledMode])

  const currentMode: ThemePreference = controlledMode ?? preference
  const next: ThemePreference = controlledMode !== undefined
    ? (controlledMode === 'dark' ? 'light' : 'dark')
    : nextTheme(preference)
  const currentLabel = t(THEME_LABEL_KEYS[currentMode])
  const nextLabel = t(THEME_LABEL_KEYS[next])
  const ariaLabel = t('common.themeSwitchAria')
    .replace('{current}', currentLabel)
    .replace('{next}', nextLabel)

  const handleCycle = () => {
    if (controlledMode !== undefined && onToggleControlled) {
      onToggleControlled()
      return
    }
    const updated = nextTheme(preference)
    setPreference(updated)
    setStoredTheme(updated)
    applyTheme(updated)
  }

  return (
    <Button
      type="button"
      variant="ghost"
      size="icon-sm"
      onClick={handleCycle}
      aria-label={ariaLabel}
      title={`${t('common.theme')}: ${currentLabel}`}
      className="h-9 w-9 rounded-full border border-[var(--control-border)] bg-background/90 text-foreground hover:border-ring/60 hover:bg-accent/70"
    >
      {currentMode === 'dark' ? (
        <MoonIcon className="size-4 text-[var(--gold)]" aria-hidden="true" />
      ) : currentMode === 'light' ? (
        <SunIcon className="size-4 text-[var(--gold)]" aria-hidden="true" />
      ) : (
        <MonitorIcon className="size-4 text-primary" aria-hidden="true" />
      )}
    </Button>
  )
}
