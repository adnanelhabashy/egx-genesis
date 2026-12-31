// #503 / ADR-0009: a Reviewer requests and approves the one-way Record Store -> Managed Table
// switch here; the Admin starts it from the Admin area. The server enforces every role check.
import { useCallback, useEffect, useRef, useState } from 'react'
import { ArrowRightLeftIcon, CheckIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import type { StorageSwitchState } from '../runtime/admin/StorageSwitchScreen'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'

const errorKeys: Record<string, StringKey> = {
  unknown_entity: 'storageSwitch.unknownEntity',
  reverse_switch_not_supported: 'storageSwitch.alreadyManaged',
  switch_exists: 'storageSwitch.changed',
  switch_not_ready: 'storageSwitch.changed',
}

const stateTexts: Record<StorageSwitchState, StringKey> = {
  Requested: 'storageSwitch.waitingApproval',
  Approved: 'storageSwitch.waitingAdmin',
  Backfilling: 'storageSwitch.running',
  DualWrite: 'storageSwitch.running',
  CutOver: 'storageSwitch.running',
  Done: 'storageSwitch.finished',
}

export interface StorageSwitchSectionProps {
  application: string
  applicationId: string
  entity: string
}

export function StorageSwitchSection({ application, applicationId, entity }: StorageSwitchSectionProps) {
  const { t, dir, locale } = useLocale()
  // undefined: not loaded; null: no switch was requested.
  const [state, setState] = useState<StorageSwitchState | null | undefined>(undefined)
  const [error, setError] = useState<StringKey | null>(null)
  const [busy, setBusy] = useState(false)
  const [confirming, setConfirming] = useState(false)
  const titleRef = useRef<HTMLHeadingElement | null>(null)
  const requestRef = useRef<HTMLButtonElement | null>(null)
  const switchUrl = `/api/admin/storage-switches/${encodeURIComponent(applicationId)}/${encodeURIComponent(entity)}`

  const load = useCallback(async () => {
    try {
      const response = await fetch(switchUrl, { credentials: 'same-origin' })
      if (!response.ok && response.status !== 404) {
        setError('storageSwitch.loadFailed')
        return
      }
      setState(response.status === 404 ? null : (await response.json() as { state: StorageSwitchState }).state)
    } catch {
      setError('storageSwitch.loadFailed')
    }
  }, [switchUrl])

  useEffect(() => { void load() }, [load])

  async function post(url: string) {
    setError(null)
    setBusy(true)
    try {
      const response = await fetch(url, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (!response.ok) {
        const body = await response.json().catch(() => null) as { error?: string } | null
        setError(errorKeys[body?.error ?? '']
          ?? (response.status === 403 ? 'storageSwitch.forbidden' : 'storageSwitch.actionFailed'))
      }
      await load()
    } catch {
      setError('storageSwitch.actionFailed')
    } finally {
      setBusy(false)
    }
  }

  async function request() {
    await post(`/api/design/applications/${encodeURIComponent(application)}/entities/${encodeURIComponent(entity)}/storage-switch`)
    setConfirming(false)
  }

  async function approve() {
    await post(`${switchUrl}/approve`)
    titleRef.current?.focus()
  }

  return (
    <section aria-labelledby="storage-switch-section-title">
      <Card>
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
          <CardTitle className="flex items-center gap-2 text-base font-semibold">
            <ArrowRightLeftIcon className="size-4 text-primary" aria-hidden="true" />
            <h3 id="storage-switch-section-title" ref={titleRef} tabIndex={-1}>{t('storageSwitch.section')}</h3>
          </CardTitle>
          {state && (
            <Badge variant={state === 'Done' ? 'success' : 'secondary'}>
              {t(`storageSwitch.state.${state}` as StringKey)}
            </Badge>
          )}
        </CardHeader>
        <CardContent className="space-y-4">
          {error && <Alert variant="destructive"><AlertDescription>{t(error)}</AlertDescription></Alert>}
          <p role="status" className="text-sm text-muted-foreground">
            {state === undefined
              ? error ? '' : t('common.loading')
              : t(state === null ? 'storageSwitch.none' : stateTexts[state])}
          </p>
          {state === null && (
            <Button ref={requestRef} type="button" variant="outline" disabled={busy} onClick={() => setConfirming(true)}>
              {t('storageSwitch.request')}
            </Button>
          )}
          {state === 'Requested' && (
            <Button type="button" loading={busy} onClick={() => void approve()}>
              <CheckIcon className="size-4" aria-hidden="true" />
              <span>{t('storageSwitch.approve')}</span>
            </Button>
          )}
        </CardContent>
      </Card>
      <Dialog open={confirming} onOpenChange={(open) => { if (!busy) setConfirming(open) }}>
        <DialogContent
          dir={dir}
          lang={locale}
          onCloseAutoFocus={(event) => {
            // After a request the button is gone, so the focus goes to the section's title.
            event.preventDefault()
            ;(requestRef.current ?? titleRef.current)?.focus()
          }}
        >
          <DialogHeader>
            <DialogTitle>{t('storageSwitch.confirmTitle')}</DialogTitle>
            <DialogDescription>{t('storageSwitch.confirmBody').replace('{entity}', entity)}</DialogDescription>
          </DialogHeader>
          <DialogFooter>
            <Button type="button" variant="outline" disabled={busy} onClick={() => setConfirming(false)}>
              {t('studio.cancel')}
            </Button>
            <Button type="button" loading={busy} onClick={() => void request()}>
              {t('storageSwitch.request')}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </section>
  )
}
