// Out-of-office delegation (#84): the caller hands their named Human Tasks to a colleague
// for a date range, only while the colleague holds the same Application Role. The delegator
// is the session user, never a form field; every refusal is named in both languages.
import { useCallback, useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'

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
    <section aria-labelledby="delegation-title" className="space-y-6">
      <h2 id="delegation-title" className="text-xl font-semibold tracking-tight">{t('runtime.delegations')}</h2>
      <Card>
        <CardContent className="pt-6">
          <form onSubmit={(event) => void create(event)} className="grid items-end gap-4 sm:grid-cols-2 lg:grid-cols-5">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('runtime.delegate')}</span>
              <Input type="text" required value={delegateId} onChange={(event) => setDelegateId(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('runtime.delegationRole')}</span>
              <Input type="text" required value={roleName} onChange={(event) => setRoleName(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('runtime.fromDate')}</span>
              <Input type="date" required value={fromDate} onChange={(event) => setFromDate(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('runtime.toDate')}</span>
              <Input type="date" required value={toDate} onChange={(event) => setToDate(event.target.value)} />
            </label>
            <Button type="submit" disabled={busy}>{t('runtime.delegateAction')}</Button>
          </form>
        </CardContent>
      </Card>
      {message && <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>}
      {items !== null && items.length === 0 && (
        <p className="py-4 text-center text-sm text-muted-foreground">{t('runtime.noDelegations')}</p>
      )}
      {items !== null && items.length > 0 && (
        <Card>
          <CardHeader>
            <CardTitle className="sr-only">{t('runtime.delegations')}</CardTitle>
          </CardHeader>
          <CardContent>
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('runtime.delegate')}</TableHead>
                  <TableHead>{t('runtime.delegationRole')}</TableHead>
                  <TableHead>{t('runtime.fromDate')}</TableHead>
                  <TableHead>{t('runtime.toDate')}</TableHead>
                  <TableHead>{t('runtime.revoke')}</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {items.map((item) => (
                  <TableRow key={item.id}>
                    <TableCell className="font-medium">{item.delegateId}</TableCell>
                    <TableCell>{item.roleName}</TableCell>
                    <TableCell>{item.fromDate}</TableCell>
                    <TableCell>{item.toDate}</TableCell>
                    <TableCell>
                      {item.revokedAt
                        ? <Badge variant="secondary">{t('runtime.revoked')}</Badge>
                        : (
                          <Button size="sm" variant="outline" disabled={busy} onClick={() => void revoke(item.id)}>
                            {t('runtime.revoke')}
                          </Button>
                        )}
                    </TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      )}
    </section>
  )
}
