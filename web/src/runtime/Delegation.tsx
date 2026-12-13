// Out-of-office delegation (#84): the caller hands their named Human Tasks to a colleague
// for a date range, only while the colleague holds the same Application Role. The delegator
// is the session user, never a form field; every refusal is named in both languages.
import { useCallback, useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'

interface DelegationInfo {
  id: string
  delegateId: string
  roleName: string
  fromDate: string
  toDate: string
  revokedAt: string | null
}

type DelegationProps = {
  applicationId: string
  currentUserId: string
}

const refusals: Record<string, StringKey> = {
  delegate_without_role: 'runtime.delegateWithoutRole',
  delegator_without_role: 'runtime.delegatorWithoutRole',
  invalid_date_range: 'runtime.invalidDateRange',
  cross_partner: 'runtime.crossPartner',
  not_a_member: 'runtime.notMember',
}

export default function Delegation({ applicationId, currentUserId }: DelegationProps) {
  const { t } = useLocale()
  const [items, setItems] = useState<DelegationInfo[] | null>(null)
  const [delegateId, setDelegateId] = useState('')
  const [roleName, setRoleName] = useState('')
  const [fromDate, setFromDate] = useState('')
  const [toDate, setToDate] = useState('')
  const [message, setMessage] = useState<StringKey | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/delegations', { credentials: 'same-origin' })
      if (response.status === 401) { setMessage('runtime.signIn'); return }
      if (!response.ok) { setMessage('runtime.loadFailed'); return }
      const body = await response.json() as { items: DelegationInfo[] }
      setItems(body.items)
      setMessage(null)
    } catch {
      setMessage('runtime.loadFailed')
    }
  }, [])

  useEffect(() => { void load() }, [load])

  const create = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    if (delegateId.trim().toLowerCase() === currentUserId.toLowerCase()) {
      setMessage('runtime.delegationSelf')
      return
    }
    setBusy(true)
    setMessage(null)
    try {
      const response = await fetch('/api/delegations', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({
          applicationId,
          delegateId: delegateId.trim(),
          roleName: roleName.trim(),
          fromDate,
          toDate,
        }),
      })
      if (response.status === 201) {
        setDelegateId('')
        setRoleName('')
        setFromDate('')
        setToDate('')
        await load()
        return
      }
      const body: unknown = await response.json().catch(() => null)
      const error = typeof body === 'object' && body !== null && 'error' in body
        ? String(body.error) : ''
      setMessage(refusals[error] ?? 'runtime.delegationFailed')
    } catch {
      setMessage('runtime.delegationFailed')
    } finally {
      setBusy(false)
    }
  }

  const revoke = async (id: string) => {
    setBusy(true)
    setMessage(null)
    try {
      const response = await fetch(`/api/delegations/${encodeURIComponent(id)}/revoke`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (!response.ok) { setMessage('runtime.revokeFailed'); return }
      await load()
    } catch {
      setMessage('runtime.revokeFailed')
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-labelledby="delegation-title">
      <h2 id="delegation-title">{t('runtime.delegations')}</h2>
      <form onSubmit={(event) => void create(event)}>
        <label>
          {t('runtime.delegate')}{' '}
          <input type="text" required value={delegateId} onChange={(event) => setDelegateId(event.target.value)} />
        </label>{' '}
        <label>
          {t('runtime.delegationRole')}{' '}
          <input type="text" required value={roleName} onChange={(event) => setRoleName(event.target.value)} />
        </label>{' '}
        <label>
          {t('runtime.fromDate')}{' '}
          <input type="date" required value={fromDate} onChange={(event) => setFromDate(event.target.value)} />
        </label>{' '}
        <label>
          {t('runtime.toDate')}{' '}
          <input type="date" required value={toDate} onChange={(event) => setToDate(event.target.value)} />
        </label>{' '}
        <button type="submit" disabled={busy}>{t('runtime.delegateAction')}</button>
      </form>
      {message && <p role="alert">{t(message)}</p>}
      {items !== null && items.length === 0 && <p>{t('runtime.noDelegations')}</p>}
      {items !== null && items.length > 0 && (
        <table>
          <thead>
            <tr>
              <th scope="col">{t('runtime.delegate')}</th>
              <th scope="col">{t('runtime.delegationRole')}</th>
              <th scope="col">{t('runtime.fromDate')}</th>
              <th scope="col">{t('runtime.toDate')}</th>
              <th scope="col">{t('runtime.revoke')}</th>
            </tr>
          </thead>
          <tbody>
            {items.map((item) => (
              <tr key={item.id}>
                <td>{item.delegateId}</td>
                <td>{item.roleName}</td>
                <td>{item.fromDate}</td>
                <td>{item.toDate}</td>
                <td>
                  {item.revokedAt
                    ? t('runtime.revoked')
                    : (
                      <button type="button" disabled={busy} onClick={() => void revoke(item.id)}>
                        {t('runtime.revoke')}
                      </button>
                    )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  )
}
