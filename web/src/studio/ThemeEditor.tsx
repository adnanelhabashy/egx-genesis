import { useEffect, useState, type ReactNode } from 'react'
import { AlertTriangleIcon, CheckCircle2Icon, PaletteIcon, SaveIcon, SparklesIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import {
  bundledFonts,
  contrastRatio,
  defaultTheme,
  pickContrastForeground,
  resolveThemeTokens,
  shellVariables,
  type LayoutTemplate,
  type ResolvedThemeTokens,
  type ThemeElevation,
  type ThemeHeaderStyle,
  type ThemeTokens,
} from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import { cn } from '../ui/lib/utils'
import { useUnsavedWarning } from './definitionDraft'

export interface ThemeEditorProps {
  initial: ThemeTokens
  bundledFonts: readonly string[]
  onSave: (theme: ThemeTokens) => Promise<void>
  onDirtyChange?: (dirty: boolean) => void
}

const MAX_LOGO_BYTES = 512 * 1024
const controlClass = 'h-10 w-full rounded-[var(--radius)] border border-[var(--control-border)] bg-[var(--input-bg)] px-3 text-sm text-foreground shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:opacity-50'
const radii = ['0rem', '0.25rem', '0.5rem', '0.75rem', '1rem', '1.5rem']
const templates: LayoutTemplate[] = ['sidebar', 'topbar', 'portal']
const elevations: ThemeElevation[] = ['flat', 'soft', 'lifted']
const headerStyles: ThemeHeaderStyle[] = ['plain', 'brand', 'tinted']

function EditorSection({
  title,
  children,
  first = false,
}: {
  title: string
  children: ReactNode
  first?: boolean
}) {
  return (
    <section className={cn(!first && 'border-t border-border pt-5')}>
      <h3 className="mb-3.5 text-xs font-semibold uppercase tracking-wider text-muted-foreground">
        {title}
      </h3>
      <div className="grid gap-4 sm:grid-cols-2">{children}</div>
    </section>
  )
}

function SegmentedControl<T extends string>({
  id,
  label,
  value,
  options,
  onChange,
}: {
  id: string
  label: string
  value: T
  options: { value: T; label: string }[]
  onChange: (value: T) => void
}) {
  return (
    <div className="space-y-1.5">
      <span id={`${id}-label`} className="block text-sm font-medium text-foreground">
        {label}
      </span>
      <div
        role="radiogroup"
        aria-labelledby={`${id}-label`}
        className="grid grid-cols-3 gap-1 rounded-[var(--radius)] border border-[var(--control-border)] bg-muted/60 p-1"
      >
        {options.map((option) => {
          const selected = value === option.value
          return (
            <button
              key={option.value}
              type="button"
              role="radio"
              aria-checked={selected}
              onClick={() => onChange(option.value)}
              className={cn(
                'min-h-8 cursor-pointer rounded-[calc(var(--radius)-2px)] px-2.5 py-1.5 text-xs font-medium transition-[background-color,color,box-shadow] duration-150',
                'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
                selected
                  ? 'bg-card text-foreground shadow-[var(--shadow-xs)] ring-1 ring-border'
                  : 'text-muted-foreground hover:text-foreground',
              )}
            >
              {option.label}
            </button>
          )
        })}
      </div>
    </div>
  )
}

function InlineContrastBadge({ ratio, minimum }: { ratio: number | null; minimum: number }) {
  const { t } = useLocale()
  const ok = ratio !== null && ratio >= minimum
  return (
    <StatusBadge
      tone={ok ? 'success' : 'destructive'}
      className="egx-tabular px-2 py-0 text-[0.6875rem]"
    >
      {ratio === null ? '—' : `${ratio.toFixed(2)}:1`} · {t(ok ? 'theme.contrastPass' : 'theme.contrastFail')}
    </StatusBadge>
  )
}

export function ThemeEditor({ initial, bundledFonts: fonts, onSave, onDirtyChange }: ThemeEditorProps) {
  const { t, dir } = useLocale()
  const [theme, setTheme] = useState<ResolvedThemeTokens>(() => resolveThemeTokens(initial))
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  // The tokens of the last successful save: any later change makes `theme` a different object.
  const [savedTheme, setSavedTheme] = useState<ResolvedThemeTokens | null>(null)
  const [savedTokens, setSavedTokens] = useState(() => JSON.stringify(theme))
  useUnsavedWarning(JSON.stringify(theme) !== savedTokens, onDirtyChange)

  const textRatio = contrastRatio(theme.text, theme.background)
  const surfaceTextRatio = contrastRatio(theme.text, theme.surface)
  const primaryRatio = contrastRatio(theme.primary, theme.background)
  const secondaryRatio = contrastRatio(theme.secondary, theme.background)
  const accentRatio = contrastRatio(theme.accent, theme.background)

  const contrastOk = textRatio !== null && textRatio >= 4.5
    && surfaceTextRatio !== null && surfaceTextRatio >= 4.5
    && primaryRatio !== null && primaryRatio >= 3.0
    && secondaryRatio !== null && secondaryRatio >= 3.0
    && accentRatio !== null && accentRatio >= 3.0

  const setToken = <K extends keyof ResolvedThemeTokens>(key: K, value: ResolvedThemeTokens[K]) =>
    setTheme((current) => ({ ...current, [key]: value }))

  const uploadLogo = (file: File | undefined) => {
    setError(null)
    if (!file) return
    setSavedTheme(null)
    if ((file.type !== 'image/png' && file.type !== 'image/jpeg') || file.size > MAX_LOGO_BYTES) {
      setError(t('theme.logoInvalid'))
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
    setSavedTheme(null)
    try {
      await onSave(theme)
      setSavedTheme(theme)
      setSavedTokens(JSON.stringify(theme))
    } catch (cause) {
      setError(cause instanceof Error && !cause.message.startsWith('save_failed_')
        ? cause.message
        : t('studio.saveFailed'))
    } finally {
      setSaving(false)
    }
  }

  const colorField = (
    key: 'primary' | 'secondary' | 'accent' | 'background' | 'surface' | 'text',
    liveBadge?: { ratio: number | null; minimum: number },
  ) => (
    <div key={key} className="space-y-1.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <label htmlFor={`theme-${key}`} className="text-sm font-medium">{t(`theme.${key}`)}</label>
        {liveBadge && <InlineContrastBadge ratio={liveBadge.ratio} minimum={liveBadge.minimum} />}
      </div>
      <div className="flex items-center gap-2">
        <input
          type="color"
          aria-hidden="true"
          tabIndex={-1}
          value={/^#[0-9a-f]{6}$/i.test(theme[key]) ? theme[key] : '#000000'}
          onChange={(event) => setToken(key, event.target.value)}
          className="size-10 shrink-0 cursor-pointer rounded-[var(--radius)] border border-input bg-transparent p-0.5"
        />
        <Input
          id={`theme-${key}`}
          value={theme[key]}
          className="egx-brand font-mono text-xs"
          onChange={(event) => setToken(key, event.target.value)}
        />
      </div>
    </div>
  )

  const previewVars = shellVariables(theme)
  const previewName = dir === 'rtl' ? (theme.nameArabic || theme.nameEnglish) : (theme.nameEnglish || theme.nameArabic)
  const primaryBtnFg = pickContrastForeground(theme.primary)

  return (
    <div className="space-y-6 pb-4">
      <div className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_24rem] lg:items-start">
        <Card className="gap-0 py-0">
          <CardHeader className="border-b border-border px-6 py-4">
            <CardTitle className="flex items-center gap-2 text-base font-semibold">
              <PaletteIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
              <span>{t('theme.description')}</span>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-6 p-6">
            <EditorSection title={t('theme.section.identity')} first>
              <div className="space-y-1.5">
                <label htmlFor="theme-name-ar" className="text-sm font-medium">{t('theme.nameArabic')}</label>
                <Input
                  id="theme-name-ar"
                  dir={dir}
                  value={theme.nameArabic}
                  onChange={(event) => setToken('nameArabic', event.target.value)}
                />
              </div>
              <div className="space-y-1.5">
                <label htmlFor="theme-name-en" className="text-sm font-medium">{t('theme.nameEnglish')}</label>
                <Input
                  id="theme-name-en"
                  dir={dir}
                  value={theme.nameEnglish}
                  onChange={(event) => setToken('nameEnglish', event.target.value)}
                />
              </div>
              <div className="space-y-1.5 sm:col-span-2">
                <label htmlFor="theme-logo" className="text-sm font-medium">{t('theme.logo')}</label>
                <div className="flex items-center gap-3 rounded-[var(--radius)] border border-border bg-muted/35 p-3">
                  <img
                    src={`data:${theme.logo.contentType};base64,${theme.logo.base64}`}
                    alt=""
                    className="size-11 shrink-0 rounded-lg border border-border bg-background object-contain p-1"
                  />
                  <Input
                    id="theme-logo"
                    type="file"
                    accept="image/png,image/jpeg"
                    onChange={(event) => uploadLogo(event.target.files?.[0])}
                  />
                </div>
              </div>
            </EditorSection>

            <EditorSection title={t('theme.section.colours')}>
              {colorField('primary')}
              {colorField('secondary')}
              {colorField('accent', { ratio: accentRatio, minimum: 3.0 })}
              {colorField('background')}
              {colorField('surface', { ratio: surfaceTextRatio, minimum: 4.5 })}
              {colorField('text')}
            </EditorSection>

            <EditorSection title={t('theme.section.typography')}>
              <div className="space-y-1.5">
                <label htmlFor="theme-font" className="text-sm font-medium">{t('theme.font')}</label>
                <select
                  id="theme-font"
                  className={controlClass}
                  value={theme.font}
                  onChange={(event) => setToken('font', event.target.value)}
                >
                  {fonts.map((font) => <option key={font} value={font}>{font}</option>)}
                </select>
              </div>
              <div className="space-y-1.5">
                <label htmlFor="theme-radius" className="text-sm font-medium">{t('theme.cornerRadius')}</label>
                <select
                  id="theme-radius"
                  className={controlClass}
                  value={theme.cornerRadius}
                  onChange={(event) => setToken('cornerRadius', event.target.value)}
                >
                  {[...new Set([...radii, theme.cornerRadius])].map((radius) =>
                    <option key={radius} value={radius}>{radius}</option>)}
                </select>
              </div>
              <div className="space-y-1.5 sm:col-span-2">
                <label htmlFor="theme-density" className="text-sm font-medium">{t('theme.density')}</label>
                <select
                  id="theme-density"
                  className={controlClass}
                  value={theme.density}
                  onChange={(event) => setToken('density', event.target.value as ThemeTokens['density'])}
                >
                  <option value="regular">{t('theme.density.regular')}</option>
                  <option value="compact">{t('theme.density.compact')}</option>
                </select>
              </div>
            </EditorSection>

            <EditorSection title={t('theme.section.layout')}>
              <div className="space-y-1.5">
                <label htmlFor="theme-mode" className="text-sm font-medium">{t('theme.mode')}</label>
                <select
                  id="theme-mode"
                  className={controlClass}
                  value={theme.mode}
                  onChange={(event) => setToken('mode', event.target.value as ThemeTokens['mode'])}
                >
                  <option value="light">{t('theme.mode.light')}</option>
                  <option value="dark">{t('theme.mode.dark')}</option>
                </select>
              </div>
              <div className="space-y-1.5">
                <label htmlFor="theme-template" className="text-sm font-medium">{t('theme.layoutTemplate')}</label>
                <select
                  id="theme-template"
                  className={controlClass}
                  value={theme.layoutTemplate}
                  onChange={(event) => setToken('layoutTemplate', event.target.value as LayoutTemplate)}
                >
                  {templates.map((template) => <option key={template} value={template}>{template}</option>)}
                </select>
              </div>
              <div className="sm:col-span-2">
                <SegmentedControl
                  id="theme-elevation"
                  label={t('theme.elevation')}
                  value={theme.elevation}
                  onChange={(value) => setToken('elevation', value)}
                  options={elevations.map((item) => ({
                    value: item,
                    label: t(`theme.elevation.${item}` as StringKey),
                  }))}
                />
              </div>
              <div className="sm:col-span-2">
                <SegmentedControl
                  id="theme-header-style"
                  label={t('theme.headerStyle')}
                  value={theme.headerStyle}
                  onChange={(value) => setToken('headerStyle', value)}
                  options={headerStyles.map((item) => ({
                    value: item,
                    label: t(`theme.headerStyle.${item}` as StringKey),
                  }))}
                />
              </div>
            </EditorSection>

            {error && (
              <Alert variant="destructive">
                <AlertDescription role="alert">{error}</AlertDescription>
              </Alert>
            )}
            {!error && savedTheme === theme && (
              <Alert variant="success">
                <AlertDescription role="status" aria-live="polite">{t('studio.saved')}</AlertDescription>
              </Alert>
            )}
          </CardContent>
        </Card>

        <aside className="space-y-5 lg:sticky lg:top-20">
          <Card className="gap-0 overflow-hidden py-0">
            <CardHeader className="border-b border-border px-5 py-4">
              <CardTitle className="flex items-center justify-between gap-2 text-sm font-semibold">
                <span>{t('theme.previewTitle')}</span>
                <span className="rounded-full border border-border bg-muted/60 px-2 py-0.5 text-[0.6875rem] font-medium text-muted-foreground">
                  {t(`theme.mode.${theme.mode}` as StringKey)} · {theme.layoutTemplate}
                </span>
              </CardTitle>
            </CardHeader>
            <CardContent className="p-4">
              <div
                data-testid="theme-live-preview"
                data-preview-mode={theme.mode}
                data-preview-elevation={theme.elevation}
                data-preview-header-style={theme.headerStyle}
                className="overflow-hidden border"
                style={{
                  ...previewVars,
                  backgroundColor: theme.background,
                  color: theme.text,
                  borderColor: 'var(--border)',
                  borderRadius: 'var(--card-radius)',
                  fontFamily: `'${theme.font}', ui-sans-serif, system-ui, sans-serif`,
                }}
              >
                {/* Mini app header per headerStyle */}
                <div
                  className="flex items-center justify-between gap-2 border-b px-3.5 py-2.5"
                  style={{
                    backgroundColor: 'var(--header-bg)',
                    color: 'var(--header-fg)',
                    borderColor: 'var(--header-border)',
                  }}
                >
                  <div className="flex min-w-0 items-center gap-2">
                    <img
                      src={`data:${theme.logo.contentType};base64,${theme.logo.base64}`}
                      alt=""
                      className="size-7 shrink-0 rounded-md border object-contain p-0.5"
                      style={{
                        borderColor: 'var(--header-control-border)',
                        backgroundColor: theme.surface,
                      }}
                    />
                    <span className="truncate text-xs font-semibold">{previewName}</span>
                  </div>
                  <span
                    className="rounded-full border px-2 py-0.5 text-[0.625rem] font-medium"
                    style={{
                      borderColor: 'var(--header-control-border)',
                      backgroundColor: 'var(--header-control-bg)',
                      color: 'var(--header-fg)',
                    }}
                  >
                    {t(`theme.headerStyle.${theme.headerStyle}` as StringKey)}
                  </span>
                </div>

                {/* Mini navigation layout strip */}
                <div className={cn('flex', theme.layoutTemplate === 'sidebar' ? 'flex-row' : 'flex-col')}>
                  {theme.layoutTemplate === 'sidebar' && (
                    <div
                      className="flex w-16 shrink-0 flex-col gap-1.5 border-e p-2 text-[0.625rem]"
                      style={{
                        backgroundColor: theme.surface,
                        borderColor: 'var(--border)',
                      }}
                    >
                      <span
                        className="truncate rounded px-1.5 py-1 font-semibold"
                        style={{
                          backgroundColor: 'var(--primary-soft)',
                          color: theme.primary,
                        }}
                      >
                        {t('runtime.home')}
                      </span>
                      <span className="truncate px-1.5 py-0.5 opacity-70">{t('runtime.myTasks')}</span>
                    </div>
                  )}

                  {theme.layoutTemplate === 'topbar' && (
                    <div
                      className="flex items-center gap-3 border-b px-3.5 py-1.5 text-[0.6875rem]"
                      style={{
                        backgroundColor: theme.surface,
                        borderColor: 'var(--border)',
                      }}
                    >
                      <span
                        className="border-b-2 pb-0.5 font-semibold"
                        style={{ borderColor: theme.accent, color: theme.primary }}
                      >
                        {t('theme.preview.tabActive')}
                      </span>
                      <span className="pb-0.5 opacity-70">{t('theme.preview.tabOther')}</span>
                    </div>
                  )}

                  {/* Mini surface card with elevation, density, radius, accent & buttons */}
                  <div className="min-w-0 flex-1" style={{ padding: 'calc(0.875rem * var(--density, 1))' }}>
                    <div
                      className="border"
                      style={{
                        backgroundColor: theme.surface,
                        borderColor: 'var(--border)',
                        borderRadius: 'var(--card-radius)',
                        boxShadow: 'var(--shadow-card)',
                        padding: 'calc(0.875rem * var(--density, 1))',
                      }}
                    >
                      <div className="flex items-start justify-between gap-2">
                        <div className="min-w-0">
                          <p className="truncate text-xs font-semibold">{t('theme.preview.sampleTitle')}</p>
                          <p className="mt-0.5 text-[0.6875rem] opacity-75">{t('theme.preview.sampleSubtitle')}</p>
                        </div>
                        <span
                          className="inline-flex shrink-0 items-center gap-1 rounded-full border px-2 py-0.5 text-[0.625rem] font-semibold"
                          style={{
                            backgroundColor: 'var(--gold-soft)',
                            borderColor: 'var(--gold-border)',
                            color: theme.accent,
                          }}
                        >
                          <SparklesIcon className="size-2.5" aria-hidden="true" />
                          <span>{t('theme.preview.accentBadge')}</span>
                        </span>
                      </div>

                      {/* Tabs + accent underline + divider */}
                      <div
                        className="mt-2.5 flex items-center gap-3 border-b text-[0.6875rem]"
                        style={{ borderColor: 'var(--gold-rule)' }}
                      >
                        <span
                          className="border-b-2 pb-1 font-semibold"
                          style={{ borderColor: theme.accent }}
                        >
                          {t('theme.preview.tabActive')}
                        </span>
                        <span className="pb-1 opacity-65">{t('theme.preview.tabOther')}</span>
                      </div>

                      <div className="mt-3 flex flex-wrap items-center gap-2">
                        <span
                          className="inline-flex items-center px-3 text-[0.6875rem] font-semibold"
                          style={{
                            height: theme.density === 'compact' ? '1.75rem' : '2rem',
                            backgroundColor: theme.primary,
                            color: primaryBtnFg,
                            borderRadius: theme.cornerRadius,
                          }}
                        >
                          {t('theme.preview.primaryAction')}
                        </span>
                        <span
                          className="inline-flex items-center border px-3 text-[0.6875rem] font-medium"
                          style={{
                            height: theme.density === 'compact' ? '1.75rem' : '2rem',
                            borderColor: theme.secondary,
                            color: theme.secondary,
                            borderRadius: theme.cornerRadius,
                          }}
                        >
                          {t('theme.preview.secondaryAction')}
                        </span>
                      </div>
                    </div>
                  </div>
                </div>
              </div>
            </CardContent>
          </Card>

          <Card className="gap-0 py-0">
            <CardContent className="p-5">
              <fieldset className="space-y-2.5">
                <legend className="mb-2 text-sm font-semibold">{t('theme.contrastTitle')}</legend>
                <ContrastRow label={t('theme.contrastText')} ratio={textRatio} minimum={4.5} />
                <ContrastRow label={t('theme.contrastSurface')} ratio={surfaceTextRatio} minimum={4.5} />
                <ContrastRow label={t('theme.contrastPrimary')} ratio={primaryRatio} minimum={3.0} />
                <ContrastRow label={t('theme.contrastSecondary')} ratio={secondaryRatio} minimum={3.0} />
                <ContrastRow label={t('theme.contrastAccent')} ratio={accentRatio} minimum={3.0} />
              </fieldset>
            </CardContent>
          </Card>
        </aside>
      </div>

      <div className="flex flex-wrap items-center justify-between gap-3 rounded-[var(--card-radius)] border border-border bg-card px-6 py-4 shadow-[var(--shadow-card)]">
        <p className="text-xs text-muted-foreground">{t('studio.unsavedHint')}</p>
        <Button type="button" disabled={!contrastOk || saving} loading={saving} onClick={() => void submit()}>
          <SaveIcon className="size-4" aria-hidden="true" />
          <span>{t('studio.saveDraft')}</span>
        </Button>
      </div>
    </div>
  )
}

function ContrastRow({ label, ratio, minimum }: { label: string; ratio: number | null; minimum: number }) {
  const { t } = useLocale()
  const ok = ratio !== null && ratio >= minimum
  return (
    <div className="flex flex-wrap items-center justify-between gap-2 rounded-lg border border-border/70 bg-muted/30 px-3 py-2 text-xs">
      <span className="font-medium text-foreground">{label}</span>
      <StatusBadge
        tone={ok ? 'success' : 'destructive'}
        icon={ok ? <CheckCircle2Icon aria-hidden="true" /> : <AlertTriangleIcon aria-hidden="true" />}
        className="egx-tabular"
      >
        {ratio === null ? '—' : `${ratio.toFixed(2)}:1`} · {t(ok ? 'theme.contrastPass' : 'theme.contrastFail')}
      </StatusBadge>
    </div>
  )
}

/** #530: a new Theme starts with the Application's own name, which the Creator can change. */
async function applicationName(slug: string): Promise<string> {
  const response = await fetch('/api/design/applications', { credentials: 'same-origin' }).catch(() => undefined)
  const body: unknown = response?.ok ? await response.json().catch(() => undefined) : undefined
  const list: unknown[] = typeof body === 'object' && body !== null && 'applications' in body && Array.isArray(body.applications)
    ? body.applications : []
  const found = list.find((item): item is { name: string } => typeof item === 'object' && item !== null
    && 'slug' in item && item.slug === slug && 'name' in item && typeof item.name === 'string')
  return found?.name ?? slug
}

export interface ThemeDefinitionEditorProps {
  application: string
  definitionKey: string
  onSaved?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

export function ThemeDefinitionEditor({ application, definitionKey, onSaved, onDirtyChange }: ThemeDefinitionEditorProps) {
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
        const name = await applicationName(application)
        if (!active) return
        setLoaded({ theme: { ...defaultTheme, nameArabic: name, nameEnglish: name }, revision: 0, generation: 0 })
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
        theme: resolveThemeTokens(parsed),
        revision: typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
          ? body.revision : 0,
        generation: 0,
      })
    })().catch(() => { if (active) setLoadError({ key: 'studio.loadFailed' }) })
    return () => { active = false }
  }, [url, application])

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
  return <ThemeEditor key={loaded.generation} initial={loaded.theme} bundledFonts={bundledFonts} onSave={save}
    onDirtyChange={onDirtyChange} />
}

function isThemeTokens(value: unknown): value is ThemeTokens {
  if (typeof value !== 'object' || value === null) return false
  const theme = value as Partial<ThemeTokens>
  return typeof theme.primary === 'string' && typeof theme.secondary === 'string'
    && typeof theme.background === 'string' && typeof theme.text === 'string'
    && typeof theme.font === 'string' && typeof theme.layoutTemplate === 'string'
    && typeof theme.logo?.contentType === 'string' && typeof theme.logo?.base64 === 'string'
}
