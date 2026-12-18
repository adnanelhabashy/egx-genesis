import { useEffect, useState } from 'react'
import { ArrowLeftIcon, ArrowRightIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as localeDir, type StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'
import { Input } from '../ui/components/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '../ui/components/select'
import { Skeleton } from '../ui/components/skeleton'
import { cn } from '../ui/lib/utils'

export type ReportTemplateKind = 'List' | 'GroupedList' | 'Summary' | 'FormLetter'

interface ReadableView {
  key: string
  entity: string
  role: string
  fields: { name: string; type: string }[]
}

export interface ReportWizardProps {
  application: string
  open: boolean
  onOpenChange: (open: boolean) => void
  onCreated: (key: string) => void
}

const templates: { kind: ReportTemplateKind; title: StringKey; hint: StringKey }[] = [
  { kind: 'List', title: 'studio.templateList', hint: 'studio.templateListHint' },
  { kind: 'GroupedList', title: 'studio.templateGroupedList', hint: 'studio.templateGroupedListHint' },
  { kind: 'Summary', title: 'studio.templateSummary', hint: 'studio.templateSummaryHint' },
  { kind: 'FormLetter', title: 'studio.templateFormLetter', hint: 'studio.templateFormLetterHint' },
]

function slugify(value: string): string {
  const slug = value.trim().replace(/[^A-Za-z0-9_-]+/g, '-').replace(/^-+|-+$/g, '')
  return /^[A-Za-z]/.test(slug) ? slug.slice(0, 63) : `report-${slug}`.slice(0, 63)
}

function TemplateThumbnail({ kind }: { kind: ReportTemplateKind }) {
  const bar = (y: number, w = 84, x = 8, h = 6) => <rect key={`${x}-${y}`} x={x} y={y} width={w} height={h} rx={2} fill="currentColor" opacity={0.22} />
  return (
    <svg viewBox="0 0 100 68" className="h-16 w-full rounded-md border border-border bg-card text-primary" aria-hidden="true">
      <rect x="0" y="0" width="100" height="68" fill="var(--muted)" opacity={0.35} />
      {kind === 'List' && (
        <>
          <rect x="6" y="8" width="88" height="10" rx="2" fill="currentColor" opacity={0.75} />
          {[24, 35, 46, 57].map((y) => bar(y))}
        </>
      )}
      {kind === 'GroupedList' && (
        <>
          <rect x="6" y="8" width="88" height="9" rx="2" fill="currentColor" opacity={0.55} />
          {[22, 32].map((y) => bar(y, 72, 16))}
          <rect x="6" y="43" width="88" height="9" rx="2" fill="currentColor" opacity={0.55} />
          {bar(57, 72, 16)}
        </>
      )}
      {kind === 'Summary' && (
        <>
          {[10, 20, 30].map((y) => bar(y))}
          <rect x="6" y="44" width="88" height="16" rx="3" fill="currentColor" opacity={0.7} />
        </>
      )}
      {kind === 'FormLetter' && (
        <>
          {[12, 26, 40, 54].map((y) => (
            <g key={y}>
              <rect x="52" y={y} width="36" height="7" rx={2} fill="currentColor" opacity={0.6} />
              <rect x="12" y={y} width="34" height="7" rx={2} fill="currentColor" opacity={0.22} />
            </g>
          ))}
        </>
      )}
    </svg>
  )
}

export default function ReportWizard({ application, open, onOpenChange, onCreated }: ReportWizardProps) {
  const { t, dir } = useLocale()
  const [step, setStep] = useState(1)
  const [views, setViews] = useState<ReadableView[] | null>(null)
  const [view, setView] = useState('')
  const [template, setTemplate] = useState<ReportTemplateKind>('List')
  const [title, setTitle] = useState('')
  const [key, setKey] = useState('')
  const [keyTouched, setKeyTouched] = useState(false)
  const [rightToLeft, setRightToLeft] = useState(dir === 'rtl')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState(false)

  useEffect(() => {
    if (!open) return
    let active = true
    setStep(1)
    setViews(null)
    setView('')
    setTemplate('List')
    setTitle('')
    setKey('')
    setKeyTouched(false)
    setRightToLeft(dir === 'rtl')
    setError(false)
    void fetch(`/api/design/applications/${encodeURIComponent(application)}/reporting-views`, {
      credentials: 'same-origin',
    }).then(async (response) => {
      if (!active) return
      if (!response.ok) {
        setViews([])
        setError(true)
        return
      }
      const body = await response.json() as { views?: ReadableView[] }
      const items = Array.isArray(body.views) ? body.views : []
      setViews(items)
      setView(items[0]?.key ?? '')
    }).catch(() => {
      if (active) {
        setViews([])
        setError(true)
      }
    })
    return () => { active = false }
  }, [application, open, dir])

  const selectedView = views?.find((item) => item.key === view)
  const validKey = /^[A-Za-z][A-Za-z0-9_-]{0,62}$/.test(key)
  const canContinue = step === 1 ? Boolean(view) : step === 3 ? Boolean(title.trim() && validKey) : true

  function updateTitle(value: string) {
    setTitle(value)
    if (!keyTouched) setKey(slugify(value))
  }

  async function create() {
    if (!canContinue || saving) return
    setSaving(true)
    setError(false)
    try {
      const response = await fetch(`/api/design/applications/${encodeURIComponent(application)}/reports`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ view, template, title: title.trim(), key, rightToLeft }),
      })
      if (!response.ok) {
        setError(true)
        return
      }
      const body = await response.json() as { key: string }
      onOpenChange(false)
      onCreated(body.key)
    } catch {
      setError(true)
    } finally {
      setSaving(false)
    }
  }

  const stepTitles: Record<number, StringKey> = {
    1: 'studio.wizardStepView',
    2: 'studio.wizardStepTemplate',
    3: 'studio.wizardStepDetails',
  }

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="sm:max-w-2xl" dir={dir}>
        <DialogHeader>
          <div className="flex items-center justify-between gap-2">
            <Badge variant="secondary">{t('studio.wizardStep').replace('{step}', String(step))}</Badge>
          </div>
          <DialogTitle>{t('studio.wizardTitle')} · {t(stepTitles[step])}</DialogTitle>
          <DialogDescription>{t('studio.wizardDescription')}</DialogDescription>
        </DialogHeader>

        {error && (
          <Alert variant="destructive">
            <AlertDescription role="alert">
              {step === 3 ? t('studio.wizardCreateFailed') : t('studio.reportLoadFailed')}
            </AlertDescription>
          </Alert>
        )}

        <div className="min-h-56 space-y-4 py-2">
          {step === 1 && (
            views === null ? (
              <div role="status" aria-label={t('common.loading')} className="space-y-2">
                <Skeleton className="h-10 w-full" />
                <Skeleton className="h-20 w-full" />
              </div>
            ) : views.length === 0 ? (
              <p role="note" className="rounded-lg border border-dashed border-border p-4 text-sm text-muted-foreground">
                {t('studio.wizardNoViews')}
              </p>
            ) : (
              <>
                <label htmlFor="wizard-view" className="block space-y-1.5 text-sm font-medium">
                  <span>{t('studio.reportView')}</span>
                  <Select value={view} onValueChange={setView}>
                    <SelectTrigger id="wizard-view" className="w-full">
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      {views.map((item) => (
                        <SelectItem key={item.key} value={item.key}>{item.key} ({item.role})</SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                </label>
                {selectedView && (
                  <div className="flex flex-wrap gap-2 rounded-lg border border-border bg-muted/40 p-3">
                    {selectedView.fields.map((field) => (
                      <Badge key={field.name} variant="outline">{field.name} · {field.type}</Badge>
                    ))}
                  </div>
                )}
              </>
            )
          )}

          {step === 2 && (
            <div role="radiogroup" aria-label={t('studio.wizardStepTemplate')} className="grid gap-3 sm:grid-cols-2">
              {templates.map((item) => (
                <label key={item.kind} className="group cursor-pointer">
                  <input
                    type="radio"
                    name="report-template"
                    value={item.kind}
                    checked={template === item.kind}
                    onChange={() => setTemplate(item.kind)}
                    className="peer sr-only"
                  />
                  <span className={cn(
                    'flex flex-col gap-2 rounded-[var(--card-radius)] border border-border bg-card p-3 transition-colors',
                    'peer-checked:border-primary peer-checked:bg-[var(--primary-soft)]',
                    'peer-focus-visible:ring-[3px] peer-focus-visible:ring-[var(--ring-soft)]',
                  )}>
                    <TemplateThumbnail kind={item.kind} />
                    <span className="font-semibold text-foreground">{t(item.title)}</span>
                    <span className="text-xs text-muted-foreground">{t(item.hint)}</span>
                  </span>
                </label>
              ))}
            </div>
          )}

          {step === 3 && (
            <div className="grid gap-4 sm:grid-cols-2">
              <label className="space-y-1.5 text-sm font-medium">
                <span className="block">{t('studio.reportName')}</span>
                <Input autoFocus value={title} onChange={(event) => updateTitle(event.target.value)} />
              </label>
              <label className="space-y-1.5 text-sm font-medium">
                <span className="block">{t('studio.reportKey')}</span>
                <Input
                  dir={localeDir('en')}
                  value={key}
                  aria-invalid={key.length > 0 && !validKey}
                  onChange={(event) => {
                    setKeyTouched(true)
                    setKey(event.target.value)
                  }}
                />
              </label>
              <label htmlFor="wizard-direction" className="space-y-1.5 text-sm font-medium sm:col-span-2">
                <span className="block">{t('studio.reportDirection')}</span>
                <Select value={rightToLeft ? 'rtl' : 'ltr'} onValueChange={(value) => setRightToLeft(value === 'rtl')}>
                  <SelectTrigger id="wizard-direction" className="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="rtl">{t('studio.reportDirectionRtl')}</SelectItem>
                    <SelectItem value="ltr">{t('studio.reportDirectionLtr')}</SelectItem>
                  </SelectContent>
                </Select>
              </label>
            </div>
          )}
        </div>

        <DialogFooter className="sm:justify-between">
          <Button type="button" variant="outline" onClick={() => step === 1 ? onOpenChange(false) : setStep(step - 1)}>
            {step === 1 ? t('studio.cancel') : t('studio.wizardBack')}
          </Button>
          <div className="flex gap-2">
            {step < 3 ? (
              <Button type="button" onClick={() => setStep(step + 1)} disabled={!canContinue}>
                <span>{t('studio.wizardNext')}</span>
                {dir === 'rtl'
                  ? <ArrowLeftIcon className="size-4" aria-hidden="true" />
                  : <ArrowRightIcon className="size-4" aria-hidden="true" />}
              </Button>
            ) : (
              <Button type="button" onClick={() => void create()} disabled={!canContinue || saving} loading={saving}>
                {t('studio.wizardCreate')}
              </Button>
            )}
          </div>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}
