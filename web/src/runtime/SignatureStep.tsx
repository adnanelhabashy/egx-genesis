// T8 Signature Step (ADR-0060): the approver draws a signature or applies a Saved Signature
// Image (owner-only), and chooses the placement in tap mode. The browser posts capture data
// only; the server produces the Signed Copy. Placement controls are keyboard accessible and
// the page preview is a same-origin, server-authorized asset.
import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { languageInfo, type StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'

export interface SignatureInfo {
  enabled: boolean
  field: string
  methods: string[]
  placementMode: 'tap' | 'fixed' | 'last-page'
  page?: number | null
  x?: number | null
  y?: number | null
}

export interface SignatureState {
  attachmentId?: string | null
  state: string
  pageCount?: number | null
  error?: string | null
  signedSha256?: string | null
  signedDocumentId?: number | null
}

export interface SignatureSubmission {
  method: 'draw' | 'saved-image'
  imageBase64?: string
  savedImageId?: string
  page?: number
  x?: number
  y?: number
  intentId?: string
}

interface SavedImage {
  id: string
  contentType: string
  width: number
  height: number
  sizeBytes: number
  createdAt: string
}

export interface SignatureStepProps {
  taskId: string
  applicationId: string
  signature: SignatureInfo
  state: SignatureState
  onChange: (submission: SignatureSubmission | null) => void
}

const STATE_MESSAGE: Record<string, StringKey> = {
  non_pdf: 'signature.nonPdf',
  missing: 'signature.missing',
  invalid: 'signature.invalid',
  hidden: 'signature.hidden',
  unavailable: 'signature.unavailable',
}

const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value))
const DEFAULT_METHODS = ['draw', 'saved-image']

export default function SignatureStep({ taskId, applicationId, signature, state, onChange }: SignatureStepProps) {
  const { t } = useLocale()
  const baseId = useId()
  const methods = signature.methods.length > 0 ? signature.methods : DEFAULT_METHODS
  const [method, setMethod] = useState<'draw' | 'saved-image'>(methods[0] === 'saved-image' ? 'saved-image' : 'draw')
  const [drawing, setDrawing] = useState<string | null>(null)
  const [saved, setSaved] = useState<SavedImage[]>([])
  const [selected, setSelected] = useState<string | null>(null)
  const [error, setError] = useState<StringKey | null>(null)
  const [savedLoaded, setSavedLoaded] = useState(false)
  const pageCount = Math.max(1, state.pageCount ?? 1)
  const [page, setPage] = useState(() => pageCount)
  const [x, setX] = useState(50)
  const [y, setY] = useState(90)
  const [previewFailed, setPreviewFailed] = useState(false)
  const [previewLoaded, setPreviewLoaded] = useState(false)
  const [previewUrl, setPreviewUrl] = useState<string | null>(null)
  const [intentId, setIntentId] = useState<string | null>(null)
  const canvasRef = useRef<HTMLCanvasElement | null>(null)
  const stroke = useRef(false)
  const last = useRef<{ x: number; y: number } | null>(null)
  const tapMode = signature.placementMode === 'tap'
  // PDF page coordinates are always top-left origin; the preview never mirrors under RTL.
  const pageDirection = languageInfo.en.direction
  const previewPage = tapMode
    ? clamp(Math.round(page), 1, pageCount)
    : signature.placementMode === 'fixed'
      ? clamp(signature.page ?? 1, 1, pageCount)
      : pageCount

  useEffect(() => {
    if (page > pageCount) setPage(pageCount)
  }, [page, pageCount])

  // Fixed and last-page steps still fetch the signing preview for the placed page: the
  // response header carries the immutable review intent echoed on completion.
  useEffect(() => {
    if (state.state !== 'ready') return
    let active = true
    setPreviewFailed(false)
    setPreviewLoaded(false)
    setPreviewUrl(null)
    setIntentId(null)
    void (async () => {
      try {
        const response = await fetch(
          `/api/tasks/${encodeURIComponent(taskId)}/signature/page/${previewPage}?applicationId=${encodeURIComponent(applicationId)}`,
          { credentials: 'same-origin' },
        )
        if (!active) return
        const header = response.headers.get('X-Signature-Intent')
        if (!response.ok || !header) { setPreviewFailed(true); return }
        const blob = await response.blob()
        if (!active) return
        // A data URL stays inside the page's img-src 'self' data: CSP without a blob allowance.
        const bytes = new Uint8Array(await blob.arrayBuffer())
        const binary = Array.from(bytes, (byte) => String.fromCharCode(byte)).join('')
        setPreviewUrl(`data:image/png;base64,${btoa(binary)}`)
        setIntentId(header)
      } catch {
        if (active) setPreviewFailed(true)
      }
    })()
    return () => {
      active = false
    }
  }, [state.state, taskId, applicationId, previewPage])

  const loadSaved = useCallback(async () => {
    try {
      const response = await fetch('/api/signatures/images', { credentials: 'same-origin' })
      if (!response.ok) return
      const body = (await response.json()) as { images?: SavedImage[] }
      setSaved(Array.isArray(body.images) ? body.images : [])
    } catch {
      // The list stays empty; the approver can still draw.
    } finally {
      setSavedLoaded(true)
    }
  }, [])

  useEffect(() => {
    if (methods.includes('saved-image')) void loadSaved()
  }, [methods, loadSaved])

  useEffect(() => {
    let submission: SignatureSubmission | null = null
    if (method === 'draw' && drawing)
      submission = { method: 'draw', imageBase64: drawing }
    else if (method === 'saved-image' && selected)
      submission = { method: 'saved-image', savedImageId: selected }
    if (!submission || !intentId || !previewLoaded || previewFailed) {
      onChange(null)
      return
    }
    submission.intentId = intentId
    if (tapMode) {
      submission.page = clamp(Math.round(page), 1, pageCount)
      submission.x = clamp(x, 0, 100) / 100
      submission.y = clamp(y, 0, 100) / 100
    }
    onChange(submission)
  }, [method, drawing, selected, page, x, y, pageCount, tapMode, intentId, previewLoaded, previewFailed, onChange])

  if (state.state !== 'ready') {
    const key = STATE_MESSAGE[state.state] ?? 'signature.invalid'
    return (
      <Alert variant="warning">
        <AlertDescription role="status">{t(key)}</AlertDescription>
      </Alert>
    )
  }

  const point = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const canvas = event.currentTarget
    const rect = canvas.getBoundingClientRect()
    return {
      x: event.clientX - rect.left,
      y: event.clientY - rect.top,
    }
  }

  const pointerDown = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const canvas = event.currentTarget
    const context = canvas.getContext('2d')
    if (!context) return
    event.currentTarget.setPointerCapture?.(event.pointerId)
    stroke.current = true
    last.current = point(event)
    context.beginPath()
    context.moveTo(last.current.x, last.current.y)
    context.lineCap = 'round'
    context.lineJoin = 'round'
    context.lineWidth = 2.5
    context.strokeStyle = '#111827'
  }

  const pointerMove = (event: React.PointerEvent<HTMLCanvasElement>) => {
    if (!stroke.current) return
    const context = event.currentTarget.getContext('2d')
    if (!context || !last.current) return
    const next = point(event)
    context.beginPath()
    context.moveTo(last.current.x, last.current.y)
    context.lineTo(next.x, next.y)
    context.stroke()
    last.current = next
  }

  const pointerUp = (event: React.PointerEvent<HTMLCanvasElement>) => {
    if (!stroke.current) return
    stroke.current = false
    last.current = null
    const url = event.currentTarget.toDataURL?.('image/png')
    if (typeof url === 'string' && url.includes(',')) setDrawing(url.slice(url.indexOf(',') + 1))
  }

  const clearDrawing = () => {
    const canvas = canvasRef.current
    const context = canvas?.getContext('2d')
    if (canvas && context) context.clearRect(0, 0, canvas.width, canvas.height)
    setDrawing(null)
  }

  const upload = async (file: File | undefined) => {
    if (!file) return
    setError(null)
    try {
      const form = new FormData()
      form.append('file', file)
      const response = await fetch('/api/signatures/images', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
        body: form,
      })
      if (!response.ok) {
        setError(response.status === 400 ? 'signature.imageInvalid' : 'signature.uploadFailed')
        return
      }
      const image = (await response.json()) as SavedImage
      setSaved((current) => [image, ...current])
      setSelected(image.id)
      setMethod('saved-image')
    } catch {
      setError('signature.uploadFailed')
    }
  }

  const remove = async (id: string) => {
    setError(null)
    try {
      const response = await fetch(`/api/signatures/images/${encodeURIComponent(id)}`, {
        method: 'DELETE',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (!response.ok) {
        setError('signature.uploadFailed')
        return
      }
      setSaved((current) => current.filter((image) => image.id !== id))
      if (selected === id) setSelected(null)
    } catch {
      setError('signature.uploadFailed')
    }
  }

  const placeFromPreview = (event: React.MouseEvent<HTMLImageElement>) => {
    const rect = event.currentTarget.getBoundingClientRect()
    if (rect.width <= 0 || rect.height <= 0) return
    const px = clamp(((event.clientX - rect.left) / rect.width) * 100, 0, 100)
    const py = clamp(((event.clientY - rect.top) / rect.height) * 100, 0, 100)
    setX(Math.round(px * 10) / 10)
    setY(Math.round(py * 10) / 10)
  }

  return (
    <section aria-labelledby={`${baseId}-title`} className="space-y-4 rounded-lg border border-border bg-muted/20 p-4">
      <h3 id={`${baseId}-title`} className="text-sm font-semibold text-foreground">{t('signature.title')}</h3>
      {error && (
        <Alert variant="destructive"><AlertDescription role="alert">{t(error)}</AlertDescription></Alert>
      )}

      {methods.length > 1 && (
        <fieldset className="space-y-2">
          <legend className="text-sm font-medium text-foreground">{t('signature.methodLabel')}</legend>
          <div className="flex flex-wrap gap-2">
            {methods.includes('draw') && (
              <Button type="button" variant={method === 'draw' ? 'default' : 'outline'}
                aria-pressed={method === 'draw'} onClick={() => setMethod('draw')}>
                {t('signature.draw')}
              </Button>
            )}
            {methods.includes('saved-image') && (
              <Button type="button" variant={method === 'saved-image' ? 'default' : 'outline'}
                aria-pressed={method === 'saved-image'} onClick={() => setMethod('saved-image')}>
                {t('signature.savedImage')}
              </Button>
            )}
          </div>
        </fieldset>
      )}

      {method === 'draw' && methods.includes('draw') && (
        <div className="space-y-2">
          <label htmlFor={`${baseId}-canvas`} className="block text-sm font-medium text-foreground">
            {t('signature.draw')}
          </label>
          <canvas
            id={`${baseId}-canvas`}
            ref={canvasRef}
            width={420}
            height={160}
            tabIndex={0}
            aria-label={t('signature.canvasLabel')}
            onPointerDown={pointerDown}
            onPointerMove={pointerMove}
            onPointerUp={pointerUp}
            onPointerCancel={pointerUp}
            className="block h-40 w-full max-w-full touch-none rounded-md border border-border bg-white focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring"
          />
          <Button type="button" variant="outline" onClick={clearDrawing} disabled={!drawing}>
            {t('signature.clear')}
          </Button>
        </div>
      )}

      {method === 'saved-image' && methods.includes('saved-image') && (
        <div className="space-y-3">
          <div className="space-y-1">
            <label htmlFor={`${baseId}-upload`} className="block text-sm font-medium text-foreground">
              {t('signature.upload')}
            </label>
            <input
              id={`${baseId}-upload`}
              type="file"
              accept="image/png,image/jpeg"
              className="block text-sm"
              onChange={(event) => void upload(event.target.files?.[0])}
            />
          </div>
          {savedLoaded && saved.length === 0 && (
            <p className="text-sm text-muted-foreground">{t('signature.noSaved')}</p>
          )}
          <ul className="space-y-2">
            {saved.map((image) => (
              <li key={image.id} className="flex flex-wrap items-center gap-2">
                <Button
                  type="button"
                  variant={selected === image.id ? 'default' : 'outline'}
                  aria-pressed={selected === image.id}
                  onClick={() => setSelected(image.id)}
                >
                  {image.contentType === 'image/png' ? 'PNG' : 'JPEG'} {image.width}×{image.height}
                </Button>
                <Button type="button" variant="ghost" onClick={() => void remove(image.id)}>
                  {t('signature.delete')}
                </Button>
              </li>
            ))}
          </ul>
        </div>
      )}

      {tapMode ? (
        <fieldset className="space-y-3">
          <legend className="text-sm font-medium text-foreground">{t('signature.placement.title')}</legend>
          <p className="text-sm text-muted-foreground">{t('signature.placement.tap')}</p>
          <div className="flex flex-wrap gap-2">
            <div className="space-y-1">
              <label htmlFor={`${baseId}-page`} className="block text-xs font-medium text-foreground">
                {t('signature.placement.page')}
              </label>
              <input
                id={`${baseId}-page`}
                type="number"
                min={1}
                max={pageCount}
                value={page}
                aria-describedby={`${baseId}-page-of`}
                onChange={(event) => {
                  const value = Number.parseInt(event.target.value, 10)
                  setPage(Number.isFinite(value) ? clamp(value, 1, pageCount) : 1)
                }}
                className="egx-tabular w-24 rounded-md border border-input bg-background px-2 py-1 text-sm"
              />
              <span id={`${baseId}-page-of`} className="block text-xs text-muted-foreground">
                {t('signature.placement.pageOf').replace('{page}', String(page)).replace('{total}', String(pageCount))}
              </span>
            </div>
            <div className="space-y-1">
              <label htmlFor={`${baseId}-x`} className="block text-xs font-medium text-foreground">
                {t('signature.placement.x')}
              </label>
              <input
                id={`${baseId}-x`}
                type="number"
                min={0}
                max={100}
                step={1}
                value={x}
                onChange={(event) => {
                  const value = Number.parseFloat(event.target.value)
                  setX(Number.isFinite(value) ? clamp(value, 0, 100) : 50)
                }}
                className="egx-tabular w-24 rounded-md border border-input bg-background px-2 py-1 text-sm"
              />
            </div>
            <div className="space-y-1">
              <label htmlFor={`${baseId}-y`} className="block text-xs font-medium text-foreground">
                {t('signature.placement.y')}
              </label>
              <input
                id={`${baseId}-y`}
                type="number"
                min={0}
                max={100}
                step={1}
                value={y}
                onChange={(event) => {
                  const value = Number.parseFloat(event.target.value)
                  setY(Number.isFinite(value) ? clamp(value, 0, 100) : 90)
                }}
                className="egx-tabular w-24 rounded-md border border-input bg-background px-2 py-1 text-sm"
              />
            </div>
            <div className="flex items-end">
              <Button type="button" variant="outline" onClick={() => { setPage(pageCount); setX(50); setY(90) }}>
                {t('signature.placement.default')}
              </Button>
            </div>
          </div>
          <p role="status" aria-live="polite" className="text-xs text-muted-foreground">
            {t('signature.placement.chosen').replace('{page}', String(page))
              .replace('{x}', String(x)).replace('{y}', String(y))}
          </p>
          {!previewFailed && previewUrl ? (
            <div dir={pageDirection} className="relative inline-block max-w-full overflow-hidden rounded-md border border-border">
              <img
                src={previewUrl}
                alt={t('signature.previewAlt').replace('{page}', String(previewPage))}
                onClick={placeFromPreview}
                onLoad={() => setPreviewLoaded(true)}
                onError={() => { setPreviewFailed(true); setPreviewLoaded(false) }}
                className="block max-h-96 w-auto max-w-full cursor-crosshair"
              />
              <span
                aria-hidden="true"
                className="pointer-events-none absolute size-6 -translate-x-1/2 -translate-y-1/2 rounded-full border-2 border-primary bg-primary/20"
                style={{ left: `${x}%`, top: `${y}%` }}
              />
            </div>
          ) : previewFailed ? (
            <p className="text-xs text-muted-foreground">{t('signature.previewUnavailable')}</p>
          ) : null}
        </fieldset>
      ) : (
        <div className="space-y-2">
          <p className="text-sm text-muted-foreground">
            {t(signature.placementMode === 'fixed' ? 'signature.placement.fixed' : 'signature.placement.lastPage')}
          </p>
          {!previewFailed && previewUrl ? (
            <div dir={pageDirection} className="relative inline-block max-w-full overflow-hidden rounded-md border border-border">
              <img
                src={previewUrl}
                alt={t('signature.previewAlt').replace('{page}', String(previewPage))}
                onLoad={() => setPreviewLoaded(true)}
                onError={() => { setPreviewFailed(true); setPreviewLoaded(false) }}
                className="block max-h-96 w-auto max-w-full"
              />
            </div>
          ) : previewFailed ? (
            <p className="text-xs text-muted-foreground">{t('signature.previewUnavailable')}</p>
          ) : null}
        </div>
      )}
    </section>
  )
}
