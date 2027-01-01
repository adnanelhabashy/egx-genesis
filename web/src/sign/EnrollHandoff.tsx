// T22 public approver-controlled TOTP handoff (ADR-0061): the approver opens
// /sign/enroll/{handoffCode} on their own device, generates the seed locally with Web Crypto,
// sees it once, and confirms possession with a 6-digit code. The seed stays in memory only.
import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from 'react'
import { CheckIcon, CopyIcon } from 'lucide-react'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Input } from '../ui/components/input'
import { dir, resolveLocale, t as translate, type Locale, type StringKey } from '../i18n/strings'
import { generateTotpSecret, totpUri } from '../totp'

type Copied = 'secret' | 'uri' | null

export default function EnrollHandoff({ handoffCode }: { handoffCode: string }) {
  const [locale, setLocale] = useState<Locale>(() =>
    resolveLocale(null, typeof navigator !== 'undefined' ? navigator.languages ?? [] : []))
  const t = useCallback((key: StringKey) => translate(locale, key), [locale])
  const baseId = useId()
  const [secret] = useState(generateTotpSecret)
  const [uri] = useState(() => totpUri(secret, 'approver'))
  const [code, setCode] = useState('')
  const [busy, setBusy] = useState(false)
  const [errorKey, setErrorKey] = useState<StringKey | null>(null)
  const [confirmationCode, setConfirmationCode] = useState<string | null>(null)
  const [copied, setCopied] = useState<Copied>(null)
  const successRef = useRef<HTMLDivElement>(null)
  const codeRef = useRef<HTMLInputElement>(null)

  useEffect(() => {
    document.documentElement.lang = locale
    document.documentElement.dir = dir(locale)
    document.title = translate(locale, 'sign.enrollTitle')
  }, [locale])

  useEffect(() => {
    if (confirmationCode) successRef.current?.focus()
  }, [confirmationCode])

  const copy = async (value: string, which: Copied) => {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(which)
    } catch {
      // The read-only field still lets the user select and copy manually.
    }
  }

  const submit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    if (busy) return
    if (code.length !== 6) {
      setErrorKey('sign.enrollCodeRequired')
      codeRef.current?.focus()
      return
    }
    setBusy(true)
    setErrorKey(null)
    try {
      const response = await fetch(`/api/sign/enroll/${encodeURIComponent(handoffCode)}/confirm`, {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ Secret: secret, Code: code.trim() }),
      })
      const body = await response.json().catch(() => null) as { confirmationCode?: string } | null
      if (!response.ok || !body?.confirmationCode) {
        setErrorKey('sign.enrollFailed')
        setCode('')
        codeRef.current?.focus()
        return
      }
      setCode('')
      setConfirmationCode(body.confirmationCode)
      // The one-time setup link is consumed; keep it out of history and reloads.
      window.history.replaceState(null, '', '/sign')
    } catch {
      setErrorKey('sign.enrollFailed')
    } finally {
      setBusy(false)
    }
  }

  return (
    <main className="mx-auto max-w-2xl space-y-6 p-4 sm:p-6" lang={locale} dir={dir(locale)}>
      <header className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-2xl font-semibold">{t('sign.enrollTitle')}</h1>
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

      {confirmationCode ? (
        <Alert variant="success" role="status" tabIndex={-1} ref={successRef}>
          <AlertDescription className="space-y-2">
            <p className="font-medium">{t('sign.enrollSuccess')}</p>
            <p>{t('sign.enrollPendingTitle')}</p>
            <p>
              <span>{t('sign.enrollConfirmationCode')}: </span>
              <strong className="font-mono text-lg tracking-widest">{confirmationCode}</strong>
            </p>
            <p>{t('sign.enrollPendingHelp')}</p>
          </AlertDescription>
        </Alert>
      ) : (
        <>
          <p>{t('sign.enrollHelp')}</p>
          <section aria-labelledby={`${baseId}-secret`} className="space-y-4">
            <h2 id={`${baseId}-secret`} className="text-xl font-semibold">{t('sign.enrollSecretHeading')}</h2>
            <p className="text-sm">{t('sign.enrollSecretHelp')}</p>
            <ol className="list-decimal space-y-1 ps-5 text-sm">
              <li>{t('totp.instruction1')}</li>
              <li>{t('totp.instruction2')}</li>
              <li>{t('totp.instruction3')}</li>
            </ol>
            <div className="space-y-1.5">
              <label htmlFor={`${baseId}-secret-input`} className="block text-sm font-medium">
                {t('totp.secretLabel')}
              </label>
              <div className="flex flex-wrap items-center gap-2">
                <Input id={`${baseId}-secret-input`} readOnly value={secret}
                  className="min-w-0 flex-1 font-mono text-sm tracking-wider" />
                <Button type="button" variant="outline" size="sm" onClick={() => void copy(secret, 'secret')}>
                  {copied === 'secret'
                    ? <CheckIcon className="size-4" aria-hidden="true" />
                    : <CopyIcon className="size-4" aria-hidden="true" />}
                  <span>{copied === 'secret' ? t('totp.copied') : t('totp.copy')}</span>
                </Button>
              </div>
            </div>
            <div className="space-y-1.5">
              <label htmlFor={`${baseId}-uri`} className="block text-sm font-medium">
                {t('totp.uriLabel')}
              </label>
              <div className="flex flex-wrap items-center gap-2">
                <Input id={`${baseId}-uri`} readOnly value={uri}
                  className="min-w-0 flex-1 font-mono text-xs" />
                <Button type="button" variant="outline" size="sm" onClick={() => void copy(uri, 'uri')}>
                  {copied === 'uri'
                    ? <CheckIcon className="size-4" aria-hidden="true" />
                    : <CopyIcon className="size-4" aria-hidden="true" />}
                  <span>{copied === 'uri' ? t('totp.copied') : t('totp.copy')}</span>
                </Button>
              </div>
            </div>
          </section>

          <section aria-labelledby={`${baseId}-confirm`} className="space-y-3">
            <h2 id={`${baseId}-confirm`} className="text-xl font-semibold">{t('sign.enrollConfirm')}</h2>
            <form className="space-y-3" onSubmit={(event) => void submit(event)} noValidate>
              <label htmlFor={`${baseId}-code`} className="block text-sm font-medium">
                {t('totp.codeLabel')}
              </label>
              <Input ref={codeRef} id={`${baseId}-code`} name="code" inputMode="numeric"
                autoComplete="one-time-code" pattern="[0-9]*" maxLength={6} required
                value={code} aria-invalid={errorKey ? true : undefined}
                aria-describedby={`${baseId}-code-hint`}
                onChange={(event) => setCode(event.target.value.replace(/\D/g, '').slice(0, 6))}
                className="h-11 w-40 text-lg tracking-widest" />
              <p id={`${baseId}-code-hint`} className="text-sm text-muted-foreground">{t('totp.codeHint')}</p>
              <div>
                <Button type="submit" loading={busy} disabled={code.length !== 6}>{t('sign.enrollConfirm')}</Button>
              </div>
            </form>
          </section>
        </>
      )}
    </main>
  )
}
