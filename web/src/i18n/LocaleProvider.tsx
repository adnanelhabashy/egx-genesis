import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { csrfToken } from '../csrf'
import { dir, resolveLocale, t, type Locale, type StringKey } from './strings'

export interface LocaleProviderProps { children: ReactNode; initialLocale?: Locale }

interface LocaleContextValue {
  locale: Locale
  dir: 'rtl' | 'ltr'
  t: (key: StringKey) => string
  setLocale: (locale: Locale) => void
}

const fallback: LocaleContextValue = {
  locale: 'en',
  dir: dir('en'),
  t: (key) => t('en', key),
  setLocale: () => {},
}

const LocaleContext = createContext<LocaleContextValue>(fallback)

export function LocaleProvider({ children, initialLocale }: LocaleProviderProps) {
  const [locale, setLocaleState] = useState<Locale>(
    () => initialLocale ?? resolveLocale(null, navigator.languages ?? []),
  )

  useEffect(() => {
    document.documentElement.lang = locale
    document.documentElement.dir = dir(locale)
  }, [locale])

  useEffect(() => {
    if (initialLocale) return
    let active = true
    void fetch('/bff/preferences', { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active || !response.ok) return
        const body: unknown = await response.json()
        if (typeof body === 'object' && body !== null && 'language' in body
          && (body.language === 'ar' || body.language === 'en')) {
          setLocaleState(body.language)
        }
      })
      .catch(() => {})
    return () => { active = false }
  }, [initialLocale])

  const setLocale = (next: Locale) => {
    setLocaleState(next)
    void (async () => {
      try {
        const token = await csrfToken()
        await fetch('/bff/preferences', {
          method: 'PUT',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
          body: JSON.stringify({ language: next }),
        })
      } catch {
        // Guests without a session keep the in-memory choice.
      }
    })()
  }

  return (
    <LocaleContext.Provider value={{ locale, dir: dir(locale), t: (key) => t(locale, key), setLocale }}>
      {children}
    </LocaleContext.Provider>
  )
}

export function useLocale(): LocaleContextValue {
  return useContext(LocaleContext)
}
