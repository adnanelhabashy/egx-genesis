// T11: the Admin-designed Email Approval layout (docs/design/email-designer.md). The browser
// edits block JSON through Puck; the server alone renders the email HTML (no custom HTML/CSS/
// scripts). The approval-link button is a fixed block: its label is editable, its URL is
// injected by the platform at send time.
import '@puckeditor/core/no-external.css'
import { Puck, type Config, type Data } from '@puckeditor/core'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { ImageIcon, MailIcon, Trash2Icon } from 'lucide-react'
import { csrfToken } from '../../csrf'
import { useLocale } from '../../i18n/LocaleProvider'
import type { Locale, StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { PageHeader } from '../../ui/components/page-header'

type BlockImage = { contentType: string; base64: string }
type Block = { type: string; text: string; image?: BlockImage | null }
type Design = {
  blocks: { ar: Block[]; en: Block[] }
  colours: { background: string; text: string; buttonBackground: string; buttonText: string }
}

const BLOCK_TYPES = ['logo', 'heading', 'text', 'button', 'divider', 'footer']

const emptyDesign: Design = {
  blocks: { ar: [], en: [] },
  colours: { background: '#ffffff', text: '#1f2937', buttonBackground: '#0f766e', buttonText: '#ffffff' },
}

const blockLabel = (locale: Locale, type: string): string =>
  ({
    logo: locale === 'ar' ? 'الشعار' : 'Logo',
    heading: locale === 'ar' ? 'عنوان' : 'Heading',
    text: locale === 'ar' ? 'نص' : 'Text',
    button: locale === 'ar' ? 'زر المراجعة والتوقيع' : 'Review-and-sign button',
    divider: locale === 'ar' ? 'فاصل' : 'Divider',
    footer: locale === 'ar' ? 'تذييل' : 'Footer',
  })[type] ?? type

function BlockView({ block, colours, locale }: { block: Block; colours: Design['colours']; locale: Locale }) {
  switch (block.type) {
    case 'logo':
      return block.image
        ? <img src={`data:${block.image.contentType};base64,${block.image.base64}`} alt="" className="mx-auto max-h-16" />
        : <p className="text-center text-muted-foreground">{blockLabel(locale, 'logo')}</p>
    case 'heading':
      return <h1 className="text-lg font-semibold" style={{ color: colours.text }}>{block.text}</h1>
    case 'text':
      return <p className="text-sm leading-6" style={{ color: colours.text }}>{block.text}</p>
    case 'button':
      return (
        <span className="inline-block rounded px-4 py-2 text-sm font-medium"
          style={{ backgroundColor: colours.buttonBackground, color: colours.buttonText }}>
          {block.text || blockLabel(locale, 'button')}
        </span>
      )
    case 'divider':
      return <hr className="border-border" />
    case 'footer':
      return <p className="text-xs" style={{ color: colours.text }}>{block.text}</p>
    default:
      return null
  }
}

function toPuck(blocks: Block[], colours: Design['colours'], locale: Locale): Data {
  return {
    root: { props: {} },
    content: blocks.map((block, index) => ({
      type: block.type,
      props: {
        // Puck requires every content item to carry an id; without it the editor crashes
        // when the loaded draft is mounted (T24/#138). Derived per locale/index so it is
        // stable across renders; fromPuck strips it before saving.
        id: `${locale}-${index}`,
        text: block.text,
        image: block.image ?? undefined,
        colours,
        locale,
      },
    })),
  }
}

function fromPuck(data: Data): Block[] {
  return (data.content ?? []).map((item) => ({
    type: item.type,
    text: typeof item.props.text === 'string' ? item.props.text : '',
    image: (item.props.image as BlockImage | undefined) ?? null,
  }))
}

// Size/type-checked image picker for the logo block: PNG or JPEG, max 256 KB, embedded as
// base64 (the server re-checks the bytes; nothing remote is ever referenced).
export function ImageField({ value, onChange }: {
  value?: BlockImage | null
  onChange: (value: BlockImage | null) => void
}) {
  const [error, setError] = useState('')
  return (
    <div className="space-y-2">
      {value && (
        <div className="flex items-center gap-2">
          <img src={`data:${value.contentType};base64,${value.base64}`} alt="" className="max-h-12" />
          <button type="button" aria-label="Remove image"
            onClick={() => { onChange(null); setError('') }}>
            <Trash2Icon className="size-4" aria-hidden="true" />
          </button>
        </div>
      )}
      <label className="flex cursor-pointer items-center gap-2 text-sm text-muted-foreground">
        <ImageIcon className="size-4" aria-hidden="true" />
        <span>{value ? 'Replace image (PNG/JPEG, max 256 KB)' : 'Choose image (PNG/JPEG, max 256 KB)'}</span>
        <input type="file" accept="image/png,image/jpeg" className="sr-only"
          onChange={(event) => {
            const file = event.target.files?.[0]
            if (!file) return
            if (file.size > 256 * 1024) {
              setError('Image exceeds the 256 KB limit.')
              return
            }
            const reader = new FileReader()
            reader.onload = () => {
              const result = String(reader.result ?? '')
              const base64 = result.slice(result.indexOf(',') + 1)
              onChange({ contentType: file.type, base64 })
              setError('')
            }
            reader.readAsDataURL(file)
          }} />
      </label>
      {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
    </div>
  )
}

function puckConfig(locale: Locale, colours: Design['colours']): Config {
  const textField = { type: 'textarea' as const }
  const components = Object.fromEntries(BLOCK_TYPES.map((type) => [
    type,
    {
      label: blockLabel(locale, type),
      fields: type === 'logo'
        ? {
            text: textField,
            image: {
              type: 'custom' as const,
              render: ({ value, onChange }: {
                value?: BlockImage | null
                onChange: (value: BlockImage | null) => void
              }) => <ImageField value={value} onChange={onChange} />,
            },
          }
        : { text: textField },
      defaultProps: { text: '' },
      render: ({ text, image }: { text?: string; image?: BlockImage }) => (
        <BlockView block={{ type, text: text ?? '', image }} colours={colours} locale={locale} />
      ),
    },
  ])) as Config['components']
  return {
    root: { render: ({ children }: { children?: React.ReactNode }) => (
      <div className="mx-auto max-w-[600px] space-y-3 p-4">{children}</div>
    ) },
    components,
  }
}

export default function EmailDesigner() {
  const { t } = useLocale()
  const [design, setDesign] = useState<Design>(emptyDesign)
  const [editLocale, setEditLocale] = useState<Locale>('en')
  const [loading, setLoading] = useState(true)
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const [preview, setPreview] = useState<string | null>(null)

  useEffect(() => {
    fetch('/api/admin/email-designer', { credentials: 'same-origin' })
      .then(async (response) => {
        if (!response.ok) throw new Error('load failed')
        const body = await response.json() as { items: { status: string; document: Design }[] }
        const published = body.items.find((item) => item.status === 'Published')?.document
        const draft = body.items.find((item) => item.status === 'Draft')?.document
        if (draft ?? published) setDesign(structuredClone(draft ?? published!) as Design)
      })
      .catch(() => setNotice(t('admin.emailDesignerLoadFailed')))
      .finally(() => setLoading(false))
  }, [t])

  const config = useMemo(() => puckConfig(editLocale, design.colours), [editLocale, design.colours])

  const save = useCallback(async (action: 'draft' | 'publish' | 'test') => {
    setBusy(true)
    setNotice('')
    try {
      const headers = {
        'Content-Type': 'application/json',
        'X-CSRF-Token': await csrfToken(),
      }
      if (action === 'test') {
        const response = await fetch('/api/admin/email-designer/test-send',
          {
            method: 'POST',
            credentials: 'same-origin',
            headers,
            body: JSON.stringify({ document: JSON.stringify(design), locale: editLocale }),
          })
        setNotice(response.ok ? t('admin.emailDesignerTestSent') : t('admin.emailDesignerSaveFailed'))
        return
      }
      const response = await fetch(action === 'draft' ? '/api/admin/email-designer/draft' : '/api/admin/email-designer/publish',
        {
          method: action === 'draft' ? 'PUT' : 'POST',
          credentials: 'same-origin',
          headers,
          body: JSON.stringify({ document: JSON.stringify(design) }),
        })
      if (response.ok) {
        setNotice(t(action === 'draft' ? 'studio.saved' : 'admin.emailDesignerPublished'))
      } else {
        const body = await response.json().catch(() => null) as { message?: string } | null
        setNotice(body?.message ?? t('admin.emailDesignerSaveFailed'))
      }
    } catch {
      setNotice(t('admin.emailDesignerSaveFailed'))
    } finally {
      setBusy(false)
    }
  }, [design, editLocale, t])

  if (loading) return <p className="p-6">{t('common.loading')}</p>

  return (
    <section aria-labelledby="email-designer-title" className="space-y-6 p-6">
      <PageHeader
        headingId="email-designer-title"
        eyebrow={t('admin.title')}
        title={t('admin.emailDesigner')}
        description={t('admin.emailDesignerDescription')}
      />
      {notice && (
        <Alert variant={notice.includes('✓') ? 'default' : 'destructive'}>
          <AlertDescription>{notice}</AlertDescription>
        </Alert>
      )}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="text-sm font-semibold">{t('admin.emailDesignerColours')}</CardTitle>
        </CardHeader>
        <CardContent className="flex flex-wrap gap-4 pt-4">
          {(['background', 'text', 'buttonBackground', 'buttonText'] as const).map((key) => (
            <label key={key} className="flex items-center gap-2 text-sm">
              <span>{t(`admin.emailDesigner${key[0].toUpperCase()}${key.slice(1)}` as StringKey)}</span>
              <Input
                type="color"
                className="h-8 w-12 p-1"
                value={design.colours[key]}
                onChange={(event) =>
                  setDesign({ ...design, colours: { ...design.colours, [key]: event.target.value } })}
              />
            </label>
          ))}
        </CardContent>
      </Card>

      <div className="flex items-center gap-2">
        {(['en', 'ar'] as const).map((option) => (
          <Button key={option} size="sm" variant={editLocale === option ? 'default' : 'outline'}
            onClick={() => setEditLocale(option)}>
            {option === 'ar' ? 'العربية' : 'English'}
          </Button>
        ))}
      </div>

      <Puck
        config={config}
        data={toPuck(design.blocks[editLocale], design.colours, editLocale)}
        onChange={(next: Data) =>
          setDesign({ ...design, blocks: { ...design.blocks, [editLocale]: fromPuck(next) } })}
      />

      <div className="flex flex-wrap gap-2">
        <Button variant="outline" size="sm" disabled={busy} onClick={() => void save('draft')}>
          {t('admin.emailDesignerSaveDraft')}
        </Button>
        <Button size="sm" disabled={busy} onClick={() => void save('publish')}>
          {t('admin.emailDesignerPublish')}
        </Button>
        <Button variant="outline" size="sm" disabled={busy}
          onClick={() => setPreview(preview ? null : renderPreview(design, editLocale))}>
          {t('runtime.reportPreview')}
        </Button>
        <Button variant="outline" size="sm" disabled={busy} onClick={() => void save('test')}>
          <MailIcon className="size-4" aria-hidden="true" />
          <span>{t('admin.emailDesignerTestSend')}</span>
        </Button>
      </div>

      {preview && (
        <iframe title={t('admin.emailDesignerPreview')} sandbox="" srcDoc={preview}
          className="h-96 w-full max-w-[640px] rounded border border-border bg-white" />
      )}
    </section>
  )
}

// A visual approximation of the server render for the on-screen preview only; the server
// (EmailDesigner.Render) is the only producer of the email HTML.
function renderPreview(design: Design, language: Locale): string {
  const rtl = language === 'ar'
  const body = design.blocks[language].map((block) => {
    switch (block.type) {
      case 'logo':
        return block.image
          ? `<p style="text-align:center"><img src="data:${block.image.contentType};base64,${block.image.base64}" alt="" width="200"/></p>` : ''
      case 'heading':
        return `<h1 style="color:${design.colours.text};font-size:22px">${escapeHtml(block.text)}</h1>`
      case 'text':
        return `<p style="color:${design.colours.text};font-size:15px;line-height:1.6">${escapeHtml(block.text).replace(/\n/g, '<br/>')}</p>`
      case 'button':
        return `<p style="text-align:center;padding:20px 0"><span style="background-color:${design.colours.buttonBackground};color:${design.colours.buttonText};padding:12px 28px;font-size:16px">${escapeHtml(block.text)}</span></p>`
      case 'divider':
        return '<hr style="border:none;border-top:1px solid #cccccc"/>'
      case 'footer':
        return `<p style="color:${design.colours.text};font-size:12px">${escapeHtml(block.text)}</p>`
      default:
        return ''
    }
  }).join('')
  return `<!doctype html><html dir="${rtl ? 'rtl' : 'ltr'}" lang="${language}"><body`
    + ` style="background-color:${design.colours.background};margin:0;padding:16px;font-family:sans-serif">`
    + `<table role="presentation" width="600" cellpadding="16" cellspacing="0" align="center" style="background-color:${design.colours.background}">${body}</table></body></html>`
}

function escapeHtml(value: string): string {
  return value.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
}
