// #243: a Partner Administrator manages their own Partner's users and confirms the 90-day
// access review (ADR-0041). The server re-checks the administrator row on every route; a 403
// replaces the form and table with the no-permission state.
import { useCallback, useEffect, useState } from 'react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Badge } from '../../ui/components/badge'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { Skeleton } from '../../ui/components/skeleton'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'
import { adminWrite } from './adminApi'

type PartnerUser = {
  id: string
  email: string
  roles: string[]
  lastConfirmedAt: string | null
}

export interface PartnerUsersScreenProps {
  partnerId: string
  canAdminister: boolean
}

const EMAIL_PATTERN = /^[^@\s]+@[^@\s]+\.[^@\s]+$/

export default function PartnerUsersScreen({ partnerId, canAdminister }: PartnerUsersScreenProps) {
  const { t } = useLocale()
  const [users, setUsers] = useState<PartnerUser[] | null>(null)
  const [email, setEmail] = useState('')
  const [periodStart, setPeriodStart] = useState(() => new Date().toISOString().slice(0, 10))
  const [error, setError] = useState<{ key: StringKey; status?: number } | null>(null)
  const [forbidden, setForbidden] = useState(false)

  const load = useCallback(async () => {
    try {
      const response = await fetch(`/api/partners/${encodeURIComponent(partnerId)}/users`, {
        credentials: 'same-origin',
      })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) {
        setError({ key: 'partnerUsers.loadFailed', status: response.status })
        return
      }
      const body = await response.json() as { items: PartnerUser[] }
      setError(null)
      setUsers(body.items)
    } catch {
      setError({ key: 'partnerUsers.loadFailed' })
    }
  }, [partnerId])

  useEffect(() => { if (canAdminister) void load() }, [canAdminister, load])

  if (!canAdminister || forbidden) {
    return <Alert variant="destructive"><AlertDescription>{t('partnerUsers.noPermission')}</AlertDescription></Alert>
  }

  const invite = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    setError(null)
    try {
      const response = await adminWrite('POST', `/api/partners/${encodeURIComponent(partnerId)}/users`, {
        email: email.trim(),
      })
      if (response.status === 403) { setForbidden(true); return }
      if (response.status === 409) { setError({ key: 'partnerUsers.emailTaken' }); return }
      if (response.status === 502) { setError({ key: 'admin.keycloakUnavailable' }); return }
      if (!response.ok) { setError({ key: 'partnerUsers.inviteFailed' }); return }
      setEmail('')
      await load()
    } catch {
      setError({ key: 'partnerUsers.inviteFailed' })
    }
  }

  const confirmReview = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    setError(null)
    try {
      const response = await adminWrite('POST',
        `/api/partners/${encodeURIComponent(partnerId)}/access-reviews/${encodeURIComponent(periodStart)}/confirm`)
      if (response.status === 403) { setForbidden(true); return }
      if (response.status === 404) { setError({ key: 'partnerUsers.reviewNotFound' }); return }
      if (response.status === 502) { setError({ key: 'admin.keycloakUnavailable' }); return }
      if (!response.ok) { setError({ key: 'partnerUsers.confirmFailed' }); return }
      await load()
    } catch {
      setError({ key: 'partnerUsers.confirmFailed' })
    }
  }

  return (
    <section aria-labelledby="partner-users-title" className="space-y-6">
      <h2 id="partner-users-title" className="text-xl font-semibold tracking-tight">{t('partnerUsers.title')}</h2>
      {error && (
        <Alert variant="destructive">
          <AlertDescription>
            {t(error.key)}{error.status !== undefined ? ` (${error.status}).` : ''}
          </AlertDescription>
        </Alert>
      )}

      <div className="grid gap-4 lg:grid-cols-2">
        <Card>
          <CardContent className="pt-6">
            <form onSubmit={event => void invite(event)} className="flex flex-wrap items-end gap-3">
              <label className="min-w-56 flex-1 space-y-1.5 text-sm font-medium">
                <span className="block">{t('partnerUsers.email')}</span>
                <Input type="email" value={email} onChange={event => setEmail(event.target.value)} required />
              </label>
              <Button type="submit" disabled={!EMAIL_PATTERN.test(email.trim())}>
                {t('partnerUsers.invite')}
              </Button>
            </form>
          </CardContent>
        </Card>

        <Card>
          <CardContent className="pt-6">
            <form onSubmit={event => void confirmReview(event)} className="flex flex-wrap items-end gap-3">
              <label className="min-w-56 flex-1 space-y-1.5 text-sm font-medium">
                <span className="block">{t('partnerUsers.periodStart')}</span>
                <Input type="date" value={periodStart} onChange={event => setPeriodStart(event.target.value)} required />
              </label>
              <Button type="submit" disabled={!periodStart}>{t('partnerUsers.confirm')}</Button>
            </form>
          </CardContent>
        </Card>
      </div>

      {users === null && !error && (
        <div className="space-y-3">
          <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
          <Skeleton aria-hidden="true" className="h-10 w-full" />
        </div>
      )}
      {users?.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t('partnerUsers.empty')}</p>}
      {users && users.length > 0 && (
        <Card>
          <CardHeader>
            <CardTitle className="sr-only">{t('partnerUsers.title')}</CardTitle>
          </CardHeader>
          <CardContent>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('partnerUsers.email')}</TableHead>
                  <TableHead>{t('partnerUsers.roles')}</TableHead>
                  <TableHead>{t('partnerUsers.lastConfirmed')}</TableHead>
                  <TableHead />
                </TableRow>
              </TableHeader>
              <TableBody>
                {users.map(user => (
                  <PartnerUserRow
                    key={user.id}
                    partnerId={partnerId}
                    user={user}
                    onChanged={load}
                    onForbidden={() => setForbidden(true)}
                    onError={key => setError(key ? { key } : null)}
                  />
                ))}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      )}
    </section>
  )
}

function PartnerUserRow({ partnerId, user, onChanged, onForbidden, onError }: {
  partnerId: string
  user: PartnerUser
  onChanged: () => Promise<void>
  onForbidden: () => void
  onError: (key: StringKey | null) => void
}) {
  const { t, locale } = useLocale()
  const [role, setRole] = useState('')
  const [busy, setBusy] = useState(false)
  const base = `/api/partners/${encodeURIComponent(partnerId)}/users/${encodeURIComponent(user.id)}`

  const changeRole = async (grant: boolean) => {
    const name = role.trim()
    if (!name) return
    setBusy(true)
    onError(null)
    try {
      const response = await adminWrite('PUT', `${base}/roles`,
        grant ? { grant: [name] } : { revoke: [name] })
      if (response.status === 403) { onForbidden(); return }
      if (response.status === 400) { onError('partnerUsers.designTimeRole'); return }
      if (response.status === 502) { onError('admin.keycloakUnavailable'); return }
      if (!response.ok) { onError('partnerUsers.roleFailed'); return }
      setRole('')
      await onChanged()
    } catch {
      onError('partnerUsers.roleFailed')
    } finally {
      setBusy(false)
    }
  }

  const remove = async () => {
    setBusy(true)
    onError(null)
    try {
      const response = await adminWrite('DELETE', base)
      if (response.status === 403) {
        const body = await response.json().catch(() => ({})) as { error?: string }
        if (body.error === 'platform_admin') onError('partnerUsers.adminRemoveRefused')
        else onForbidden()
        return
      }
      if (response.status === 502) { onError('admin.keycloakUnavailable'); return }
      if (!response.ok) { onError('partnerUsers.removeFailed'); return }
      await onChanged()
    } catch {
      onError('partnerUsers.removeFailed')
    } finally {
      setBusy(false)
    }
  }

  return (
    <TableRow>
      <TableCell className="font-medium">{user.email}</TableCell>
      <TableCell>
        {user.roles.length > 0
          ? <div className="flex flex-wrap gap-1">{user.roles.map(item => <Badge key={item} variant="secondary">{item}</Badge>)}</div>
          : t('partnerUsers.noRoles')}
      </TableCell>
      <TableCell>
        {t('partnerUsers.lastConfirmed')}:{' '}
        {user.lastConfirmedAt
          ? <time dateTime={user.lastConfirmedAt}>{formatDate(locale, user.lastConfirmedAt)}</time>
          : t('partnerUsers.never')}
      </TableCell>
      <TableCell>
        <div className="flex flex-wrap items-center gap-2">
          <label className="inline-flex items-center gap-2 text-sm font-medium">
            {t('partnerUsers.role')}
            <Input className="h-8 w-32" value={role} onChange={event => setRole(event.target.value)} />
          </label>
          <Button size="sm" type="button" disabled={busy || !role.trim()} onClick={() => void changeRole(true)}>
            {t('admin.grant')}
          </Button>
          <Button size="sm" variant="outline" type="button" disabled={busy || !role.trim()} onClick={() => void changeRole(false)}>
            {t('admin.revoke')}
          </Button>
          <Button size="sm" variant="destructive" type="button" disabled={busy} onClick={() => void remove()}>
            {t('partnerUsers.remove')}
          </Button>
        </div>
      </TableCell>
    </TableRow>
  )
}
