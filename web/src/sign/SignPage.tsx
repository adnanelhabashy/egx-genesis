// T9 Email Approval confirm/sign/receipt page (ADR-0061): public, outside the authenticated
// Runtime shell and sharing no cookie or session with normal sign-in. GET/HEAD of the link
// only serves this shell; TOTP is verified before any document is requested; the server
// produces the Signed Copy and returns a receipt (never the document).
import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { Button } from '../ui/components/button'
import { Alert, AlertDescription } from '../ui/components/alert'
import { dir, resolveLocale, t as translate, type Locale, type StringKey } from '../i18n/strings'
import EnrollHandoff from './EnrollHandoff'

interface SessionInfo {
  taskName: string
  signature: {
    methods: string[]
    placementMode: 'tap' | 'fixed' | 'last-page'
    page?: number | null
    x?: number | null
    y?: number | null
  } | null
  signatureState: { state: string; pageCount?: number | null; error?: string | null } | null
  outcomes: string[]
  savedImages: { id: string; contentType: string; width: number; height: number }[]
  csrfToken: string
  expiresAt: string
}

interface Receipt {
  outcome: string
  decision: string
  completedAt: string
  approverId: string
  method?: string | null
  originalSha256?: string | null
  signedSha256?: string | null
  signedDocumentId?: number | null
  signedFileId?: number | null
  commentRef?: string | null
}

type SignaturePayload = {
  method: 'draw' | 'saved-image'
  imageBase64?: string
  savedImageId?: string
  page?: number
  x?: number
  y?: number
  intentId?: string
}

type Phase = 'totp' | 'session' | 'receipt' | 'invalid'

const TOKEN_PATH = /^\/sign\/([^/]+)$/
const ENROLL_PATH = /^\/sign\/enroll\/([^/]+)$/

function SignFlow() {
  const [locale, setLocale] = useState<Locale>(() =>
    resolveLocale(null, typeof navigator !== 'undefined' ? navigator.languages ?? [] : []))
  const t = useCallback((key: StringKey) => translate(locale, key), [locale])
  const baseId = useId()
  const [phase, setPhase] = useState<Phase>(() =>
    TOKEN_PATH.test(location.pathname) ? 'totp' : 'session')
  const initialToken = TOKEN_PATH.exec(location.pathname)?.[1] ?? null
  const [code, setCode] = useState('')
  const [busy, setBusy] = useState(false)
  const [errorKey, setErrorKey] = useState<StringKey | null>(null)
  const [session, setSession] = useState<SessionInfo | null>(null)
  const [receipt, setReceipt] = useState<Receipt | null>(null)
  const [page, setPage] = useState(1)
  const [pageUrl, setPageUrl] = useState<string | null>(null)
  const [pageLoading, setPageLoading] = useState(false)
  const [pageFailed, setPageFailed] = useState(false)
  const [previewLoaded, setPreviewLoaded] = useState(false)
  const [intentId, setIntentId] = useState<string | null>(null)
  const [method, setMethod] = useState<'draw' | 'saved-image'>('draw')
  const [drawn, setDrawn] = useState<string | null>(null)
  const [selectedImage, setSelectedImage] = useState<string | null>(null)
  const [signX, setSignX] = useState(50)
  const [signY, setSignY] = useState(90)
  const [comment, setComment] = useState('')
  const canvasRef = useRef<HTMLCanvasElement | null>(null)
  const stroke = useRef(false)
  const last = useRef<{ x: number; y: number } | null>(null)

  useEffect(() => {
    document.documentElement.lang = locale
    document.documentElement.dir = dir(locale)
    document.title = translate(locale, 'sign.title')
  }, [locale])

  const loadReceipt = useCallback(async () => {
    try {
      const response = await fetch('/api/sign/session/receipt', { credentials: 'same-origin' })
      if (!response.ok) return false
      const body = (await response.json()) as Receipt
      setReceipt(body)
      setPhase('receipt')
      return true
    } catch {
      return false
    }
  }, [])

  const loadSession = useCallback(async () => {
    try {
      const response = await fetch('/api/sign/session', { credentials: 'same-origin' })
      if (!response.ok) {
        if (await loadReceipt()) return
        setPhase('invalid')
        setErrorKey('sign.invalidLink')
        return
      }
      const body = (await response.json()) as SessionInfo
      const total = Math.max(1, body.signatureState?.pageCount ?? 1)
      const placement = body.signature?.placementMode ?? 'last-page'
      setSession(body)
      setPage(Math.min(total, Math.max(1, placement === 'tap'
        ? body.signature?.page ?? total
        : placement === 'fixed' ? body.signature?.page ?? 1 : total)))
      setSignX(body.signature?.placementMode === 'tap' && body.signature.x != null
        ? Math.round(body.signature.x * 100) : 50)
      setSignY(body.signature?.placementMode === 'tap' && body.signature.y != null
        ? Math.round(body.signature.y * 100) : 90)
      const methods = body.signature?.methods ?? ['draw', 'saved-image']
      setMethod(methods.includes('draw') ? 'draw' : 'saved-image')
      setPhase('session')
      setErrorKey(null)
    } catch {
      setPhase('invalid')
      setErrorKey('sign.invalidLink')
    }
  }, [loadReceipt])

  useEffect(() => {
    if (initialToken) return
    void loadSession()
  }, [initialToken, loadSession])

  const pageCount = Math.max(1, session?.signatureState?.pageCount ?? 1)

  useEffect(() => {
    if (phase !== 'session' || !session) return
    let active = true
    setPageLoading(true)
    setPageFailed(false)
    setPreviewLoaded(false)
    setPageUrl(null)
    setIntentId(null)
    void (async () => {
      try {
        const response = await fetch(`/api/sign/session/pages/${page}`, { credentials: 'same-origin' })
        if (!active) return
        const header = response.headers.get('X-Signature-Intent')
        if (!response.ok || !header) { setPageFailed(true); return }
        const blob = await response.blob()
        if (!active) return
        // A data URL stays inside the page's img-src 'self' data: CSP without a blob allowance.
        const bytes = new Uint8Array(await blob.arrayBuffer())
        const binary = Array.from(bytes, (byte) => String.fromCharCode(byte)).join('')
        setPageUrl(`data:image/png;base64,${btoa(binary)}`)
        setIntentId(header)
      } catch {
        if (active) setPageFailed(true)
      } finally {
        if (active) setPageLoading(false)
      }
    })()
    return () => {
      active = false
    }
  }, [page, phase, session])

  const verify = async (event: React.FormEvent) => {
    event.preventDefault()
    if (!initialToken || busy) return
    setBusy(true)
    setErrorKey(null)
    try {
      const response = await fetch(`/api/sign/${encodeURIComponent(initialToken)}/verify`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code: code.trim() }),
      })
      if (!response.ok) {
        setErrorKey('sign.verificationFailed')
        setCode('')
        return
      }
      const body = (await response.json()) as { csrfToken?: string }
      // Clean the URL after verification; the raw token is dropped from history and state.
      window.history.replaceState(null, '', '/sign')
      setSession((current) => current ? { ...current, csrfToken: body.csrfToken ?? current.csrfToken } : current)
      await loadSession()
    } catch {
      setErrorKey('sign.verificationFailed')
    } finally {
      setBusy(false)
    }
  }

  const point = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const rect = event.currentTarget.getBoundingClientRect()
    return { x: event.clientX - rect.left, y: event.clientY - rect.top }
  }

  const pointerDown = (event: React.PointerEvent<HTMLCanvasElement>) => {
    const context = event.currentTarget.getContext('2d')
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
    context.lineTo(next.x, next.y)
    context.stroke()
    last.current = next
  }

  const pointerUp = () => {
    if (!stroke.current) return
    stroke.current = false
    last.current = null
    const canvas = canvasRef.current
    setDrawn(canvas ? canvas.toDataURL('image/png') : null)
  }

  const clearCanvas = () => {
    const canvas = canvasRef.current
    const context = canvas?.getContext('2d')
    if (canvas && context) context.clearRect(0, 0, canvas.width, canvas.height)
    setDrawn(null)
  }

  const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value))

  const signaturePayload = (): SignaturePayload | null => {
    if (!intentId) return null
    if (method === 'draw') {
      if (!drawn) return null
      const prefix = 'data:image/png;base64,'
      const imageBase64 = drawn.startsWith(prefix) ? drawn.slice(prefix.length) : drawn
      return { method: 'draw', imageBase64, intentId }
    }
    if (!selectedImage) return null
    return { method: 'saved-image', savedImageId: selectedImage, intentId }
  }

  const decide = async (outcome: 'Approve' | 'Reject') => {
    if (!session || busy) return
    setErrorKey(null)
    let signature: SignaturePayload | null = null
    if (outcome === 'Approve') {
      if (!intentId || !previewLoaded) { setErrorKey('sign.documentUnavailable'); return }
      signature = signaturePayload()
      if (!signature) { setErrorKey('sign.signatureRequired'); return }
      if (session.signature?.placementMode === 'tap') {
        signature.page = clamp(Math.round(page), 1, pageCount)
        signature.x = clamp(signX, 0, 100) / 100
        signature.y = clamp(signY, 0, 100) / 100
      }
    }
    if (outcome === 'Reject') {
      if (!comment.trim()) { setErrorKey('sign.commentRequired'); return }
      if (comment.trim().length > 2000) { setErrorKey('sign.commentTooLong'); return }
    }
    setBusy(true)
    try {
      const response = await fetch('/api/sign/session/decision', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-Sign-CSRF': session.csrfToken },
        body: JSON.stringify({
          outcome,
          comment: outcome === 'Reject' ? comment.trim() : undefined,
          signature: outcome === 'Approve' ? signature : undefined,
        }),
      })
      const body: unknown = await response.json().catch(() => ({}))
      if (!response.ok) {
        const error = typeof body === 'object' && body !== null && 'error' in body
          && typeof body.error === 'string' ? body.error : ''
        if (error === 'comment_required') setErrorKey('sign.commentRequired')
        else if (error === 'comment_too_long') setErrorKey('sign.commentTooLong')
        else if (error === 'signature_required') setErrorKey('sign.signatureRequired')
        else if (error === 'signature_refused') setErrorKey('sign.signatureRefused')
        else if (error === 'document_store_unavailable') setErrorKey('sign.signatureUnavailable')
        else setErrorKey('sign.invalidSession')
        return
      }
      setReceipt(body as Receipt)
      setPhase('receipt')
      window.scrollTo?.({ top: 0 })
    } catch {
      setErrorKey('sign.invalidSession')
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="mx-auto max-w-3xl space-y-6 p-4 sm:p-6" lang={locale} dir={dir(locale)}>
      <header className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">{t('sign.title')}</h1>
        <div role="group" aria-label={t('common.language')} className="flex gap-2">
          <Button type="button" variant={locale === 'ar' ? 'default' : 'outline'} size="sm"
            aria-pressed={locale === 'ar'} onClick={() => setLocale('ar')}>العربية</Button>
          <Button type="button" variant={locale === 'en' ? 'default' : 'outline'} size="sm"
            aria-pressed={locale === 'en'} onClick={() => setLocale('en')}>English</Button>
        </div>
      </header>

      {errorKey && (
        <Alert variant="destructive">
          <AlertDescription aria-live="assertive">{t(errorKey)}</AlertDescription>
        </Alert>
      )}

      {phase === 'totp' && (
        <section aria-labelledby={`${baseId}-totp`} className="space-y-4">
          <h2 id={`${baseId}-totp`} className="text-xl font-semibold">{t('sign.totpHeading')}</h2>
          <p>{t('sign.totpHelp')}</p>
          <form className="space-y-3" onSubmit={verify}>
            <label htmlFor={`${baseId}-code`} className="block font-medium">{t('sign.totpLabel')}</label>
            <input id={`${baseId}-code`} name="code" inputMode="numeric" autoComplete="one-time-code"
              pattern="[0-9]*" maxLength={6} required value={code}
              onChange={(event) => setCode(event.target.value.replace(/\D/g, '').slice(0, 6))}
              className="h-11 w-40 rounded border px-3 text-lg tracking-widest" />
            <div>
              <Button type="submit" loading={busy} disabled={code.length !== 6}>{t('sign.verify')}</Button>
            </div>
          </form>
        </section>
      )}

      {phase === 'invalid' && (
        <p role="status" aria-live="polite">{t('sign.invalidLink')}</p>
      )}

      {phase === 'session' && session && (
        <div className="space-y-6">
          <section aria-labelledby={`${baseId}-doc`} className="space-y-3">
            <h2 id={`${baseId}-doc`} className="text-xl font-semibold">{t('sign.documentHeading')}</h2>
            <p className="text-sm opacity-80">{session.taskName}</p>
            <div className="flex items-center justify-between gap-3">
              <Button type="button" variant="outline" size="sm" disabled={page <= 1}
                onClick={() => setPage((value) => Math.max(1, value - 1))}>
                {t('sign.previousPage')}
              </Button>
              <span aria-live="polite">{t('sign.pageLabel')
                .replace('{page}', String(page)).replace('{total}', String(pageCount))}</span>
              <Button type="button" variant="outline" size="sm" disabled={page >= pageCount}
                onClick={() => setPage((value) => Math.min(pageCount, value + 1))}>
                {t('sign.nextPage')}
              </Button>
            </div>
            {pageLoading && <p role="status">{t('sign.documentLoading')}</p>}
            {pageFailed && <p role="alert">{t('sign.documentUnavailable')}</p>}
            {pageUrl && !pageFailed && (
              <img src={pageUrl} alt={t('sign.pageAlt').replace('{page}', String(page))}
                onLoad={() => setPreviewLoaded(true)}
                className="mx-auto max-w-full rounded border bg-white" />
            )}
          </section>

          {session.signature && (
            <section aria-labelledby={`${baseId}-sig`} className="space-y-4">
              <h2 id={`${baseId}-sig`} className="text-xl font-semibold">{t('sign.signatureHeading')}</h2>
              <fieldset className="space-y-2">
                <legend className="font-medium">{t('sign.methodLabel')}</legend>
                {(session.signature.methods.length > 0
                  ? session.signature.methods : ['draw', 'saved-image']).map((value) => (
                  <label key={value} className="flex items-center gap-2">
                    <input type="radio" name={`${baseId}-method`} value={value}
                      checked={method === value}
                      onChange={() => setMethod(value === 'saved-image' ? 'saved-image' : 'draw')} />
                    <span>{value === 'saved-image' ? t('sign.savedImage') : t('sign.draw')}</span>
                  </label>
                ))}
              </fieldset>

              {method === 'draw' && (
                <div className="space-y-2">
                  <canvas ref={canvasRef} width={520} height={160} role="img"
                    aria-label={t('sign.canvasLabel')}
                    className="w-full max-w-full touch-none rounded border bg-white"
                    onPointerDown={pointerDown} onPointerMove={pointerMove}
                    onPointerUp={pointerUp} onPointerCancel={pointerUp} onPointerLeave={pointerUp} />
                  <Button type="button" variant="outline" size="sm" onClick={clearCanvas}>
                    {t('sign.clear')}
                  </Button>
                </div>
              )}

              {method === 'saved-image' && (
                <div className="space-y-2">
                  {session.savedImages.length === 0 && <p>{t('sign.noSaved')}</p>}
                  {session.savedImages.length > 0 && (
                    <fieldset className="space-y-2">
                      <legend className="font-medium">{t('sign.savedImage')}</legend>
                      {session.savedImages.map((image) => (
                        <label key={image.id} className="flex items-center gap-2">
                          <input type="radio" name={`${baseId}-saved`} value={image.id}
                            checked={selectedImage === image.id}
                            onChange={() => setSelectedImage(image.id)} />
                          <span>{image.width} × {image.height} ({image.contentType})</span>
                        </label>
                      ))}
                    </fieldset>
                  )}
                </div>
              )}

              {session.signature.placementMode === 'tap' ? (
                <fieldset className="space-y-2">
                  <legend className="font-medium">{t('sign.placementHeading')}</legend>
                  <p className="text-sm">{t('sign.placementHelp')}</p>
                  <div className="grid gap-3 sm:grid-cols-3">
                    <label className="block space-y-1">
                      <span>{t('sign.placementPage')}</span>
                      <input type="number" min={1} max={pageCount} value={page}
                        onChange={(event) => setPage(clamp(Number(event.target.value) || 1, 1, pageCount))}
                        className="h-10 w-full rounded border px-2" />
                    </label>
                    <label className="block space-y-1">
                      <span>{t('sign.placementX')}</span>
                      <input type="number" min={0} max={100} value={signX}
                        onChange={(event) => setSignX(Number(event.target.value) || 0)}
                        className="h-10 w-full rounded border px-2" />
                    </label>
                    <label className="block space-y-1">
                      <span>{t('sign.placementY')}</span>
                      <input type="number" min={0} max={100} value={signY}
                        onChange={(event) => setSignY(Number(event.target.value) || 0)}
                        className="h-10 w-full rounded border px-2" />
                    </label>
                  </div>
                </fieldset>
              ) : (
                <p className="text-sm">{t('sign.placementFixed')}</p>
              )}
            </section>
          )}

          <section aria-labelledby={`${baseId}-decision`} className="space-y-3">
            <h2 id={`${baseId}-decision`} className="text-xl font-semibold">{t('sign.commentHeading')}</h2>
            <label htmlFor={`${baseId}-comment`} className="block font-medium">
              {t('sign.commentLabel')}
            </label>
            <textarea id={`${baseId}-comment`} rows={3} maxLength={2000} value={comment}
              onChange={(event) => setComment(event.target.value)}
              className="w-full rounded border p-2" />
            <div className="flex flex-wrap gap-3">
              {session.outcomes.includes('Approve') && (
                <Button type="button" loading={busy} onClick={() => void decide('Approve')}>
                  {t('sign.approve')}
                </Button>
              )}
              {session.outcomes.includes('Reject') && (
                <Button type="button" variant="destructive" loading={busy}
                  onClick={() => void decide('Reject')}>
                  {t('sign.reject')}
                </Button>
              )}
            </div>
          </section>
        </div>
      )}

      {phase === 'receipt' && receipt && (
        <section aria-labelledby={`${baseId}-receipt`} className="space-y-4">
          <h2 id={`${baseId}-receipt`} className="text-xl font-semibold">{t('sign.receiptHeading')}</h2>
          <p role="status" className="text-lg font-medium">
            {receipt.decision === 'reject' ? t('sign.receiptReject') : t('sign.receiptApprove')}
          </p>
          <dl className="grid gap-2 sm:grid-cols-[max-content_1fr]">
            <dt className="font-medium">{t('sign.receiptTime')}</dt>
            <dd>{receipt.completedAt}</dd>
            <dt className="font-medium">{t('sign.receiptApprover')}</dt>
            <dd className="break-all">{receipt.approverId}</dd>
            {receipt.method && (
              <>
                <dt className="font-medium">{t('sign.receiptMethod')}</dt>
                <dd>{receipt.method}</dd>
              </>
            )}
            {receipt.originalSha256 && (
              <>
                <dt className="font-medium">{t('sign.receiptOriginalHash')}</dt>
                <dd className="break-all font-mono text-sm">{receipt.originalSha256}</dd>
              </>
            )}
            {receipt.signedSha256 && (
              <>
                <dt className="font-medium">{t('sign.receiptSignedHash')}</dt>
                <dd className="break-all font-mono text-sm">{receipt.signedSha256}</dd>
              </>
            )}
          </dl>
          {receipt.decision === 'reject' && <p className="text-sm">{t('sign.receiptCommentRef')}</p>}
          <p className="text-sm opacity-80">{t('sign.receiptNoDocument')}</p>
        </section>
      )}
    </main>
  )
}

/** /sign/{token} is the approval flow; /sign/enroll/{handoffCode} is the public TOTP handoff. */
export default function SignPage() {
  const [handoffCode] = useState(() => {
    const match = ENROLL_PATH.exec(location.pathname)
    return match ? decodeURIComponent(match[1]) : null
  })
  return handoffCode ? <EnrollHandoff handoffCode={handoffCode} /> : <SignFlow />
}

