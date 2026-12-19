// #100 / ADR-0009: the one-way Record Store -> Managed Table switch. A Reviewer approves;
// the Admin starts, resumes and cuts over. The server enforces every role check.
import { useCallback, useEffect, useState } from 'react'
import { ArrowLeftIcon, CheckIcon, PlayIcon, RocketIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Badge } from '../../ui/components/badge'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { PageHeader } from '../../ui/components/page-header'
import { AdminGate } from './AdminApp'
import { adminWrite } from './adminApi'

export type StorageSwitchState = 'Requested' | 'Approved' | 'Backfilling' | 'DualWrite' | 'CutOver' | 'Done'

export interface StorageSwitchScreenProps {
  applicationId: string
  entity: string
  state: StorageSwitchState
  canApprove: boolean
  canStart: boolean
  onApprove: () => Promise<void>
  onStart: () => Promise<void>
  onCutOver: () => Promise<void>
  errors: string[]
}

export function StorageSwitchScreen({
  applicationId,
  entity,
  state,
  canApprove,
  canStart,
  onApprove,
  onStart,
  onCutOver,
  errors,
}: StorageSwitchScreenProps) {
  const { t } = useLocale()
  const [busy, setBusy] = useState(false)

  const run = async (action: () => Promise<void>) => {
    setBusy(true)
    try {
      await action()
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-labelledby="storage-switch-title" className="space-y-6">
      <PageHeader
        headingId="storage-switch-title"
        eyebrow={t('storageSwitch.eyebrow')}
        title={`${entity} · ${t('storageSwitch.title')}`}
      />
      {errors.length > 0 && (
        <Alert variant="destructive">
          <AlertDescription>
            <ul className="list-disc ps-5">
              {errors.map((error, index) => <li key={index}>{error}</li>)}
            </ul>
          </AlertDescription>
        </Alert>
      )}
      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="text-sm font-semibold">{t('storageSwitch.state')}</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4 pt-5">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className="font-mono text-xs text-muted-foreground">{applicationId}</span>
            <Badge variant={state === 'Done' ? 'success' : 'secondary'} data-testid="switch-state">
              {t(`storageSwitch.state.${state}` as StringKey)}
            </Badge>
          </div>
          {state === 'Backfilling' && (
            <p role="status" className="text-sm text-muted-foreground">{t('storageSwitch.backfilling')}</p>
          )}
          <div className="flex flex-wrap gap-2">
            {canApprove && state === 'Requested' && (
              <Button type="button" disabled={busy} onClick={() => void run(onApprove)}>
                <CheckIcon className="size-4" aria-hidden="true" />
                <span>{t('storageSwitch.approve')}</span>
              </Button>
            )}
            {canStart && state === 'Approved' && (
              <Button type="button" disabled={busy} onClick={() => void run(onStart)}>
                <PlayIcon className="size-4" aria-hidden="true" />
                <span>{t('storageSwitch.start')}</span>
              </Button>
            )}
            {canStart && state === 'DualWrite' && (
              <Button type="button" disabled={busy} onClick={() => void run(onCutOver)}>
                <RocketIcon className="size-4" aria-hidden="true" />
                <span>{t('storageSwitch.cutOver')}</span>
              </Button>
            )}
          </div>
        </CardContent>
      </Card>
    </section>
  )
}

type SwitchStatus = {
  state: StorageSwitchState
  mismatchedIds?: string[]
}

/** /admin/applications/{applicationId}/entities/{entity}/storage-switch (#100). */
export function AdminStorageSwitch({ applicationId, entity }: { applicationId: string; entity: string }) {
  const { t } = useLocale()
  const [state, setState] = useState<StorageSwitchState | null>(null)
  const [mismatchedIds, setMismatchedIds] = useState<string[]>([])
  const [canApprove, setCanApprove] = useState(false)
  const [canStart, setCanStart] = useState(false)
  const [errors, setErrors] = useState<string[]>([])

  const load = useCallback(async () => {
    const base = `/api/admin/storage-switches/${encodeURIComponent(applicationId)}/${encodeURIComponent(entity)}`
    try {
      const [userResponse, statusResponse] = await Promise.all([
        fetch('/bff/user', { credentials: 'same-origin' }),
        fetch(base, { credentials: 'same-origin' }),
      ])
      const user = userResponse.ok ? await userResponse.json() as { groups?: string[] } : {}
      const isAdmin = user.groups?.includes('egx-admins') ?? false
      setCanStart(isAdmin)
      if (statusResponse.status === 404) {
        setState(null)
        setCanApprove(isAdmin)
        return
      }
      if (!statusResponse.ok) {
        setErrors([t('storageSwitch.loadFailed')])
        return
      }
      const body = await statusResponse.json() as SwitchStatus
      setState(body.state)
      setMismatchedIds(body.mismatchedIds ?? [])
      setCanApprove(isAdmin)
    } catch {
      setErrors([t('storageSwitch.loadFailed')])
    }
  }, [applicationId, entity, t])

  useEffect(() => { void load() }, [load])

  const act = async (path: string, method: 'POST' = 'POST') => {
    setErrors([])
    try {
      const response = await adminWrite(method, `/api/admin/storage-switches/${encodeURIComponent(applicationId)}/${encodeURIComponent(entity)}${path}`)
      if (!response.ok) {
        const body = await response.json().catch(() => null) as { error?: string } | null
        setErrors([body?.error ?? t('storageSwitch.actionFailed')])
        return
      }
      await load()
    } catch {
      setErrors([t('storageSwitch.actionFailed')])
    }
  }

  return (
    <AdminGate>
      <div className="space-y-4">
        <Button asChild variant="outline" size="sm">
          <a href="/admin">
            <ArrowLeftIcon className="size-4 rtl:rotate-180" aria-hidden="true" />
            <span>{t('admin.back')}</span>
          </a>
        </Button>
        {state === null ? (
          <Card>
            <CardContent className="space-y-3 pt-5">
              <p className="text-sm text-muted-foreground">{t('storageSwitch.notRequested')}</p>
              {canApprove && (
                <Button type="button" onClick={() => void act('/request')}>
                  <CheckIcon className="size-4" aria-hidden="true" />
                  <span>{t('storageSwitch.request')}</span>
                </Button>
              )}
            </CardContent>
          </Card>
        ) : (
          <StorageSwitchScreen
            applicationId={applicationId}
            entity={entity}
            state={state}
            canApprove={canApprove}
            canStart={canStart}
            onApprove={() => act('/approve')}
            onStart={() => act('/start')}
            onCutOver={() => act('/cut-over')}
            errors={[...errors, ...mismatchedIds.map(id => `${t('storageSwitch.mismatch')}: ${id}`)]}
          />
        )}
      </div>
    </AdminGate>
  )
}
