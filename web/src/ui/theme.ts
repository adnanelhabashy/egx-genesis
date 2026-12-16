export const THEME_STORAGE_KEY = 'genesis-theme'

export type ThemePreference = 'system' | 'light' | 'dark'
export type ResolvedTheme = 'light' | 'dark'

const VALID_PREFERENCES = new Set<ThemePreference>(['system', 'light', 'dark'])

export function isThemePreference(value: string | null): value is ThemePreference {
  return value !== null && VALID_PREFERENCES.has(value as ThemePreference)
}

export function getStoredTheme(storage?: Storage): ThemePreference {
  try {
    const store = storage ?? (typeof localStorage !== 'undefined' ? localStorage : undefined)
    const raw = store?.getItem(THEME_STORAGE_KEY) ?? null
    return isThemePreference(raw) ? raw : 'system'
  } catch {
    return 'system'
  }
}

export function setStoredTheme(preference: ThemePreference, storage?: Storage): void {
  try {
    const store = storage ?? (typeof localStorage !== 'undefined' ? localStorage : undefined)
    store?.setItem(THEME_STORAGE_KEY, preference)
  } catch {
    // Ignore storage quota or private-mode restrictions; runtime class still updates.
  }
}

export function prefersDarkScheme(): boolean {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return false
  return window.matchMedia('(prefers-color-scheme: dark)').matches
}

export function resolveTheme(preference: ThemePreference, systemPrefersDark = prefersDarkScheme()): ResolvedTheme {
  if (preference === 'dark') return 'dark'
  if (preference === 'light') return 'light'
  return systemPrefersDark ? 'dark' : 'light'
}

export function nextTheme(preference: ThemePreference): ThemePreference {
  if (preference === 'system') return 'light'
  if (preference === 'light') return 'dark'
  return 'system'
}

export function applyTheme(preference: ThemePreference, root?: HTMLElement): ResolvedTheme {
  const target = root ?? (typeof document !== 'undefined' ? document.documentElement : undefined)
  const resolved = resolveTheme(preference)
  if (target) {
    target.classList.toggle('dark', resolved === 'dark')
    target.dataset.themePreference = preference
    target.style.colorScheme = resolved
  }
  return resolved
}

export function subscribeSystemTheme(onChange: () => void): () => void {
  if (typeof window === 'undefined' || typeof window.matchMedia !== 'function') return () => {}
  const media = window.matchMedia('(prefers-color-scheme: dark)')
  const listener = () => onChange()
  media.addEventListener?.('change', listener)
  return () => media.removeEventListener?.('change', listener)
}

/** Applied before first React paint in `main.tsx` (inline scripts are blocked by CSP). */
export function initTheme(): ThemePreference {
  const preference = getStoredTheme()
  applyTheme(preference)
  return preference
}
