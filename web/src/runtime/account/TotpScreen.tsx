// T22 self-service authenticator setup (ADR-0061): status, local Web Crypto seed generation,
// one-time secret/URI display with copy, 6-digit code confirmation, and reset with confirmation.
import { useCallback, useEffect, useId, useRef, useState, type FormEvent } from 'react'
import { CheckIcon, CopyIcon, ShieldCheckIcon } from 'lucide-react'
import { csrfToken } from '../../csrf'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { generateTotpSecret, totpUri } from '../../totp'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { PageHeader } from '../../ui/components/page-header'
import { StatusBadge } from '../../ui/components/status-badge'

type Phase = 'idle' | 'enrolling'

interface TotpScreenProps {
  userId?: string
}

async function responseError(response: Response, fallback: StringKey): Promise<StringKey> {
  if (response.status === 401) return 'runtime.signIn'
  const body: unknown = await response.json().catch(() => null)
  const code = typeof body === 'object' && body !== null && 'error' in body ? String(body.error) : ''
  if (code === 'invalid_code') return 'totp.confirmFailed'
  if (code === 'invalid_secret') return 'totp.startFailed'
  return fallback
}

export default function TotpScreen({ userId }: TotpScreenProps) {
  const { t } = useLocale()
  const baseId = useId()
  const [confirmed, setConfirmed] = useState<boolean | null>(null)
  const [phase, setPhase] = useState<Phase>('idle')
  const [secret, setSecret] = useState<string | null>(null)
  const [uri, setUri] = useState<string | null>(null)
  const [code, setCode] = useState('')
  const [busy, setBusy] = useState(false)
  const [errorKey, setErrorKey] = useState<StringKey | null>(null)
  const [copied, setCopied] = useState<'secret' | 'uri' | null>(null)
  const [confirmReset, setConfirmReset] = useState(false)
  const [noticeKey, setNoticeKey] = useState<StringKey | null>(null)
  const setupHeadingRef = useRef<HTMLHeadingElement>(null)
  const codeRef = useRef<HTMLInputElement>(null)

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/account/totp', { credentials: 'same-origin', cache: 'no-store' })
      if (!response.ok) {
        setErrorKey(await responseError(response, 'totp.loadFailed'))
        return
      }
      const body = await response.json() as { confirmed?: boolean }
      setConfirmed(body.confirmed === true)
      setErrorKey(null)
    } catch {
      setErrorKey('totp.loadFailed')
    }
  }, [])

  useEffect(() => { void load() }, [load])

  useEffect(() => {
    if (phase === 'enrolling') setupHeadingRef.current?.focus()
  }, [phase])

  const start = async () => {
    if (busy) return
    setBusy(true)
    setErrorKey(null)
    setNoticeKey(null)
    setConfirmReset(false)
    const nextSecret = generateTotpSecret()
    const nextUri = totpUri(nextSecret, userId)
    try {
      const response = await fetch('/api/account/totp/enroll', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ secret: nextSecret }),
      })
      if (!response.ok) {
        setErrorKey(await responseError(response, 'totp.startFailed'))
        return
      }
      setConfirmed(false)
      setSecret(nextSecret)
      setUri(nextUri)
      setCode('')
      setCopied(null)
      setPhase('enrolling')
    } catch {
      setErrorKey('totp.startFailed')
    } finally {
      setBusy(false)
    }
  }

  const cancelSetup = () => {
    setSecret(null)
    setUri(null)
    setCode('')
    setCopied(null)
    setErrorKey(null)
    setPhase('idle')
  }

  const confirm = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    if (busy || !secret) return
    if (code.length !== 6) {
      setErrorKey('totp.codeRequired')
      codeRef.current?.focus()
      return
    }
    setBusy(true)
    setErrorKey(null)
    try {
      const response = await fetch('/api/account/totp/confirm', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ code: code.trim() }),
      })
      if (!response.ok) {
        setErrorKey(await responseError(response, 'totp.confirmFailed'))
        setCode('')
        codeRef.current?.focus()
        return
      }
      setSecret(null)
      setUri(null)
      setCode('')
      setCopied(null)
      setPhase('idle')
      setConfirmed(true)
      setNoticeKey('totp.confirmSuccess')
    } catch {
      setErrorKey('totp.confirmFailed')
    } finally {
      setBusy(false)
    }
  }

  const reset = async () => {
    if (busy) return
    setBusy(true)
    setErrorKey(null)
    setNoticeKey(null)
    try {
      const response = await fetch('/api/account/totp/reset', {
        method: 'POST',
        credentials: 'same-origin',
        cache: 'no-store',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (!response.ok) {
        setErrorKey(await responseError(response, 'totp.resetFailed'))
        return
      }
      setConfirmReset(false)
      setSecret(null)
      setUri(null)
      setPhase('idle')
      setConfirmed(false)
      setNoticeKey('totp.resetDone')
    } catch {
      setErrorKey('totp.resetFailed')
    } finally {
      setBusy(false)
    }
  }

  const copy = async (value: string, which: 'secret' | 'uri') => {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(which)
    } catch {
      // The read-only field still lets the user select and copy manually.
    }
  }

  return (
    <section aria-labelledby="totp-title" className="space-y-6">
      <PageHeader
        headingId="totp-title"
        eyebrow={t('runtime.nav.workspace')}
        title={t('totp.title')}
        description={t('totp.description')}
      />

      {errorKey && (
        <Alert variant="destructive">
          <AlertDescription aria-live="assertive">{t(errorKey)}</AlertDescription>
        </Alert>
      )}
      {noticeKey && !errorKey && (
        <Alert variant="success" role="status">
          <AlertDescription>{t(noticeKey)}</AlertDescription>
        </Alert>
      )}

      {confirmed === null && !errorKey && (
        <Card>
          <CardContent className="pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
          </CardContent>
        </Card>
      )}

      {confirmed !== null && (
        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle className="flex items-center gap-2">
              <ShieldCheckIcon className="size-4 text-primary" aria-hidden="true" />
              <h3 className="text-base font-semibold">{t('totp.statusHeading')}</h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-4 pt-5">
            <div role="status">
              <StatusBadge tone={confirmed ? 'success' : 'neutral'}>
                {confirmed ? t('totp.statusConfirmed') : t('totp.statusPending')}
              </StatusBadge>
            </div>
            {phase === 'idle' && (
              <div className="flex flex-wrap items-center gap-2">
                <Button type="button" loading={busy} disabled={busy} onClick={() => void start()}>
                  {confirmed ? t('totp.restart') : t('totp.start')}
                </Button>
                {confirmed && (confirmReset ? (
                  <>
                    <Button type="button" variant="destructive" loading={busy} disabled={busy}
                      onClick={() => void reset()}>{t('totp.resetConfirm')}</Button>
                    <Button type="button" variant="ghost" disabled={busy}
                      onClick={() => setConfirmReset(false)}>{t('tokens.cancel')}</Button>
                  </>
                ) : (
                  <Button type="button" variant="outline" disabled={busy}
                    onClick={() => setConfirmReset(true)}>{t('totp.reset')}</Button>
                ))}
              </div>
            )}
            {confirmed && confirmReset && (
              <p className="text-sm text-muted-foreground">{t('totp.resetHelp')}</p>
            )}
          </CardContent>
        </Card>
      )}

      {phase === 'enrolling' && secret && uri && (
        <Card>
          <CardHeader className="border-b border-border pb-3">
            <CardTitle>
              <h3 id={`${baseId}-setup`} ref={setupHeadingRef} tabIndex={-1}
                className="text-base font-semibold outline-none">
                {t('totp.setupHeading')}
              </h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-4 pt-5">
            <Alert variant="warning">
              <AlertDescription>{t('totp.secretOnce')}</AlertDescription>
            </Alert>
            <ol className="list-decimal space-y-1 ps-5 text-sm">
              <li>{t('totp.instruction1')}</li>
              <li>{t('totp.instruction2')}</li>
              <li>{t('totp.instruction3')}</li>
            </ol>
            <div className="space-y-1.5">
              <label htmlFor={`${baseId}-secret`} className="block text-sm font-medium">
                {t('totp.secretLabel')}
              </label>
              <div className="flex flex-wrap items-center gap-2">
                <Input id={`${baseId}-secret`} readOnly value={secret}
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
            <form className="space-y-3" onSubmit={(event) => void confirm(event)} noValidate>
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
              <div className="flex flex-wrap items-center gap-2">
                <Button type="submit" loading={busy} disabled={code.length !== 6}>{t('totp.confirm')}</Button>
                <Button type="button" variant="ghost" disabled={busy} onClick={cancelSetup}>
                  {t('totp.cancelSetup')}
                </Button>
              </div>
            </form>
          </CardContent>
        </Card>
      )}
    </section>
  )
}
