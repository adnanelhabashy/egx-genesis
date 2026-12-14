// #243: a Partner Administrator manages their own Partner's users and confirms the 90-day
// access review (ADR-0041). The server re-checks the administrator row on every route; a 403
// replaces the form and table with the no-permission state.
import { useCallback, useEffect, useState } from 'react'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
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
    return <p role="alert">{t('partnerUsers.noPermission')}</p>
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
    <section aria-labelledby="partner-users-title">
      <h2 id="partner-users-title">{t('partnerUsers.title')}</h2>
      {error && (
        <p role="alert">
          {t(error.key)}{error.status !== undefined ? ` (${error.status}).` : ''}
        </p>
      )}

      <form onSubmit={event => void invite(event)}>
        <label>{t('partnerUsers.email')}{' '}
          <input type="email" value={email} onChange={event => setEmail(event.target.value)} required />
        </label>{' '}
        <button type="submit" disabled={!EMAIL_PATTERN.test(email.trim())}>
          {t('partnerUsers.invite')}
        </button>
      </form>

      <form onSubmit={event => void confirmReview(event)}>
        <label>{t('partnerUsers.periodStart')}{' '}
          <input type="date" value={periodStart} onChange={event => setPeriodStart(event.target.value)} required />
        </label>{' '}
        <button type="submit" disabled={!periodStart}>{t('partnerUsers.confirm')}</button>
      </form>

      {users === null && !error && <p role="status">{t('common.loading')}</p>}
      {users?.length === 0 && <p>{t('partnerUsers.empty')}</p>}
      {users && users.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('partnerUsers.email')}</th>
              <th>{t('partnerUsers.roles')}</th>
              <th>{t('partnerUsers.lastConfirmed')}</th>
              <th />
            </tr>
          </thead>
          <tbody>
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
          </tbody>
        </table>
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
    <tr>
      <td>{user.email}</td>
      <td>{user.roles.length > 0 ? user.roles.join(', ') : t('partnerUsers.noRoles')}</td>
      <td>
        {t('partnerUsers.lastConfirmed')}:{' '}
        {user.lastConfirmedAt
          ? <time dateTime={user.lastConfirmedAt}>{formatDate(locale, user.lastConfirmedAt)}</time>
          : t('partnerUsers.never')}
      </td>
      <td>
        <label>{t('partnerUsers.role')}{' '}
          <input value={role} onChange={event => setRole(event.target.value)} />
        </label>{' '}
        <button type="button" disabled={busy || !role.trim()} onClick={() => void changeRole(true)}>
          {t('admin.grant')}
        </button>{' '}
        <button type="button" disabled={busy || !role.trim()} onClick={() => void changeRole(false)}>
          {t('admin.revoke')}
        </button>{' '}
        <button type="button" disabled={busy} onClick={() => void remove()}>
          {t('partnerUsers.remove')}
        </button>
      </td>
    </tr>
  )
}
