import { useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { bundledFonts, defaultTheme, type LayoutTemplate, type ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { contrastRatio } from './pageA11y'

export interface ThemeEditorProps {
  initial: ThemeTokens
  bundledFonts: readonly string[]
  onSave: (theme: ThemeTokens) => Promise<void>
}

const MAX_LOGO_BYTES = 512 * 1024
const controlClass = 'h-9 w-full rounded-md border border-input bg-background px-2 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50 disabled:opacity-50'
const radii = ['0rem', '0.25rem', '0.5rem', '0.75rem', '1rem', '1.5rem']
const templates: LayoutTemplate[] = ['sidebar', 'topbar', 'portal']

export function ThemeEditor({ initial, bundledFonts: fonts, onSave }: ThemeEditorProps) {
  const { t } = useLocale()
  const [theme, setTheme] = useState(initial)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const textRatio = contrastRatio(theme.text, theme.background)
  const primaryRatio = contrastRatio(theme.primary, theme.background)
  const secondaryRatio = contrastRatio(theme.secondary, theme.background)
  const contrastOk = textRatio !== null && textRatio >= 4.5
    && primaryRatio !== null && primaryRatio >= 3.0
    && secondaryRatio !== null && secondaryRatio >= 3.0

  const setToken = <K extends keyof ThemeTokens>(key: K, value: ThemeTokens[K]) =>
    setTheme((current) => ({ ...current, [key]: value }))

  const uploadLogo = (file: File | undefined) => {
    setError(null)
    if (!file) return
    if (file.type !== 'image/png' && file.type !== 'image/jpeg' || file.size > MAX_LOGO_BYTES) {
      setError('theme.logoInvalid')
      return
    }
    const reader = new FileReader()
    reader.onload = () => {
      const dataUrl = typeof reader.result === 'string' ? reader.result : ''
      const base64 = dataUrl.split(',')[1]
      if (base64) setToken('logo', { contentType: file.type, base64 })
    }
    reader.readAsDataURL(file)
  }

  const submit = async () => {
    if (!contrastOk || saving) return
    setSaving(true)
    setError(null)
    try {
      await onSave(theme)
    } catch (cause) {
      setError(cause instanceof Error && !cause.message.startsWith('save_failed_')
        ? cause.message
        : t('studio.saveFailed'))
    } finally {
      setSaving(false)
    }
  }

  const colorField = (key: 'primary' | 'secondary' | 'background' | 'text') => (
    <div key={key} className="space-y-1">
      <label htmlFor={`theme-${key}`} className="text-sm font-medium">{t(`theme.${key}`)}</label>
      <div className="flex items-center gap-2">
        <input
          type="color"
          aria-hidden="true"
          tabIndex={-1}
          value={/^#[0-9a-f]{6}$/i.test(theme[key]) ? theme[key] : '#000000'}
          onChange={(event) => setToken(key, event.target.value)}
          className="size-9 shrink-0 rounded-md border border-input"
        />
        <Input id={`theme-${key}`} value={theme[key]} dir="ltr"
          onChange={(event) => setToken(key, event.target.value)} />
      </div>
    </div>
  )

  return (
    <Card>
      <CardContent className="space-y-5 pt-6">
        <div className="grid gap-4 sm:grid-cols-2">
          <div className="space-y-1">
            <label htmlFor="theme-name-ar" className="text-sm font-medium">{t('theme.nameArabic')}</label>
            <Input id="theme-name-ar" dir="rtl" value={theme.nameArabic}
              onChange={(event) => setToken('nameArabic', event.target.value)} />
          </div>
          <div className="space-y-1">
            <label htmlFor="theme-name-en" className="text-sm font-medium">{t('theme.nameEnglish')}</label>
            <Input id="theme-name-en" dir="ltr" value={theme.nameEnglish}
              onChange={(event) => setToken('nameEnglish', event.target.value)} />
          </div>
          {colorField('primary')}
          {colorField('secondary')}
          {colorField('background')}
          {colorField('text')}
          <div className="space-y-1">
            <label htmlFor="theme-font" className="text-sm font-medium">{t('theme.font')}</label>
            <select id="theme-font" className={controlClass} value={theme.font}
              onChange={(event) => setToken('font', event.target.value)}>
              {fonts.map((font) => <option key={font} value={font}>{font}</option>)}
            </select>
          </div>
          <div className="space-y-1">
            <label htmlFor="theme-radius" className="text-sm font-medium">{t('theme.cornerRadius')}</label>
            <select id="theme-radius" className={controlClass} value={theme.cornerRadius}
              onChange={(event) => setToken('cornerRadius', event.target.value)}>
              {[...new Set([...radii, theme.cornerRadius])].map((radius) =>
                <option key={radius} value={radius}>{radius}</option>)}
            </select>
          </div>
          <div className="space-y-1">
            <label htmlFor="theme-density" className="text-sm font-medium">{t('theme.density')}</label>
            <select id="theme-density" className={controlClass} value={theme.density}
              onChange={(event) => setToken('density', event.target.value as ThemeTokens['density'])}>
              <option value="regular">{t('theme.density.regular')}</option>
              <option value="compact">{t('theme.density.compact')}</option>
            </select>
          </div>
          <div className="space-y-1">
            <label htmlFor="theme-mode" className="text-sm font-medium">{t('theme.mode')}</label>
            <select id="theme-mode" className={controlClass} value={theme.mode}
              onChange={(event) => setToken('mode', event.target.value as ThemeTokens['mode'])}>
              <option value="light">{t('theme.mode.light')}</option>
              <option value="dark">{t('theme.mode.dark')}</option>
            </select>
          </div>
          <div className="space-y-1 sm:col-span-2">
            <label htmlFor="theme-template" className="text-sm font-medium">{t('theme.layoutTemplate')}</label>
            <select id="theme-template" className={controlClass} value={theme.layoutTemplate}
              onChange={(event) => setToken('layoutTemplate', event.target.value as LayoutTemplate)}>
              {templates.map((template) => <option key={template} value={template}>{template}</option>)}
            </select>
          </div>
          <div className="space-y-1 sm:col-span-2">
            <label htmlFor="theme-logo" className="text-sm font-medium">{t('theme.logo')}</label>
            <div className="flex items-center gap-3">
              <img src={`data:${theme.logo.contentType};base64,${theme.logo.base64}`} alt="" className="size-10 rounded-md border border-border object-contain" />
              <Input id="theme-logo" type="file" accept="image/png,image/jpeg" dir="ltr"
                onChange={(event) => uploadLogo(event.target.files?.[0])} />
            </div>
          </div>
        </div>

        <fieldset className="space-y-2 rounded-md border border-border p-4">
          <legend className="px-1 text-sm font-semibold">{t('theme.contrastTitle')}</legend>
          <ContrastRow label={t('theme.contrastText')} ratio={textRatio} minimum={4.5} />
          <ContrastRow label={t('theme.contrastPrimary')} ratio={primaryRatio} minimum={3.0} />
          <ContrastRow label={t('theme.contrastSecondary')} ratio={secondaryRatio} minimum={3.0} />
        </fieldset>

        {error && (
          <Alert variant="destructive">
            <AlertDescription role="alert">{error}</AlertDescription>
          </Alert>
        )}
        <Button type="button" disabled={!contrastOk || saving} onClick={() => void submit()}>
          {t('studio.saveDraft')}
        </Button>
      </CardContent>
    </Card>
  )
}

function ContrastRow({ label, ratio, minimum }: { label: string; ratio: number | null; minimum: number }) {
  const { t } = useLocale()
  const ok = ratio !== null && ratio >= minimum
  return (
    <div className="flex items-center justify-between gap-3 text-sm">
      <span>{label}</span>
      <span className={ok ? 'text-primary' : 'text-destructive'} dir="ltr">
        {ratio === null ? '—' : `${ratio.toFixed(2)}:1`} · {t(ok ? 'theme.contrastPass' : 'theme.contrastFail')}
      </span>
    </div>
  )
}

export interface ThemeDefinitionEditorProps {
  application: string
  definitionKey: string
  onSaved?: () => void
}

export function ThemeDefinitionEditor({ application, definitionKey, onSaved }: ThemeDefinitionEditorProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/Theme/${encodeURIComponent(definitionKey)}`
  const [loaded, setLoaded] = useState<{ theme: ThemeTokens; revision: number; generation: number } | null>(null)
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      const response = await fetch(url, { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 404) {
        setLoaded({ theme: defaultTheme, revision: 0, generation: 0 })
        return
      }
      if (!response.ok) {
        setLoadError({ key: 'studio.loadFailed', detail: `${response.status}` })
        return
      }
      const body: unknown = await response.json()
      const raw = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
        ? body.content : undefined
      const parsed: unknown = raw === undefined ? undefined : JSON.parse(raw)
      if (!isThemeTokens(parsed)) {
        setLoadError({ key: 'studio.loadFailed' })
        return
      }
      setLoaded({
        theme: parsed,
        revision: typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
          ? body.revision : 0,
        generation: 0,
      })
    })().catch(() => { if (active) setLoadError({ key: 'studio.loadFailed' }) })
    return () => { active = false }
  }, [url])

  async function save(next: ThemeTokens) {
    const response = await fetch(url, {
      method: 'PUT',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
      body: JSON.stringify({ content: JSON.stringify(next), expectedRevision: loaded?.revision ?? 0 }),
    })
    if (response.status === 409) {
      const body: unknown = await response.json().catch(() => undefined)
      const current = typeof body === 'object' && body !== null && 'currentRevision' in body
        ? String(body.currentRevision) : ''
      throw new Error(`${t('theme.conflict').replace('{revision}', current)}`)
    }
    if (!response.ok) throw new Error(`save_failed_${response.status}`)
    const body: unknown = await response.json()
    setLoaded((previous) => previous && {
      ...previous,
      theme: next,
      revision: typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
        ? body.revision : previous.revision + 1,
    })
    onSaved?.()
  }

  if (loadError) return <Alert variant="destructive"><AlertDescription>{t(loadError.key)}{loadError.detail ? ` (${loadError.detail})` : ''}</AlertDescription></Alert>
  if (!loaded) return <div role="status" aria-label={t('common.loading')} className="space-y-3"><Skeleton aria-hidden="true" className="h-64 w-full" /></div>
  return <ThemeEditor key={loaded.generation} initial={loaded.theme} bundledFonts={bundledFonts} onSave={save} />
}

function isThemeTokens(value: unknown): value is ThemeTokens {
  if (typeof value !== 'object' || value === null) return false
  const theme = value as Partial<ThemeTokens>
  return typeof theme.primary === 'string' && typeof theme.secondary === 'string'
    && typeof theme.background === 'string' && typeof theme.text === 'string'
    && typeof theme.font === 'string' && typeof theme.layoutTemplate === 'string'
    && typeof theme.logo?.contentType === 'string' && typeof theme.logo?.base64 === 'string'
}
