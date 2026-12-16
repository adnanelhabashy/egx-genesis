// Out-of-office delegation (#84): the caller hands their named Human Tasks to a colleague
// for a date range, only while the colleague holds the same Application Role. The delegator
// is the session user, never a form field; the roles and colleagues offered come from the
// server (/api/delegations/choices) so nobody types an id. Every refusal is named in both languages.
import { useCallback, useEffect, useState } from 'react'
import { ArrowRightLeftIcon, CheckIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { StatusBadge } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { cn } from '../ui/lib/utils'
import { userInitials } from '../ui/userInitials'

interface DelegationInfo {
  id: string
  delegateId: string
  delegateName?: string
  roleName: string
  fromDate: string
  toDate: string
  revokedAt: string | null
}

interface Colleague { id: string; displayName: string; username: string; department?: string | null }
interface RoleChoice { role: string; users: Colleague[] }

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

const optionClass = (selected: boolean) => cn(
  'rounded-lg border px-3 py-2 text-start text-sm transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
  selected ? 'border-primary bg-primary/10 text-foreground' : 'border-border bg-card hover:bg-muted',
)

export default function Delegation({ applicationId, currentUserId }: DelegationProps) {
  const { t } = useLocale()
  const [items, setItems] = useState<DelegationInfo[] | null>(null)
  const [choices, setChoices] = useState<RoleChoice[] | null>(null)
  const [delegateId, setDelegateId] = useState('')
  const [roleName, setRoleName] = useState('')
  const [fromDate, setFromDate] = useState('')
  const [toDate, setToDate] = useState('')
  const [message, setMessage] = useState<StringKey | null>(null)
  const [busy, setBusy] = useState(false)

  // Delegations are per Application: the API answers only on an Application address.
  const hasApplication = applicationId !== ''

  const load = useCallback(async () => {
    try {
      const [list, pick] = await Promise.all([
        fetch('/api/delegations', { credentials: 'same-origin' }),
        fetch('/api/delegations/choices', { credentials: 'same-origin' }),
      ])
      if (list.status === 401) { setMessage('runtime.signIn'); return }
      if (!list.ok) { setMessage('runtime.delegationsLoadFailed'); return }
      setItems((await list.json() as { items: DelegationInfo[] }).items)
      if (pick.ok) {
        const loaded = (await pick.json() as { roles: RoleChoice[] }).roles
        setChoices(loaded)
        if (loaded.length === 1) setRoleName((current) => current || loaded[0].role)
      } else {
        setChoices([])
      }
      setMessage(null)
    } catch {
      setMessage('runtime.delegationsLoadFailed')
    }
  }, [])

  useEffect(() => { if (hasApplication) void load() }, [hasApplication, load])

  const colleagues = choices?.find((choice) => choice.role === roleName)?.users ?? []

  const selectRole = (role: string) => {
    setRoleName(role)
    setDelegateId('')
  }

  const create = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    if (delegateId.toLowerCase() === currentUserId.toLowerCase()) {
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
        body: JSON.stringify({ applicationId, delegateId, roleName, fromDate, toDate }),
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

  const header = (
    <PageHeader
      headingId="delegation-title"
      eyebrow={t('runtime.nav.workspace')}
      title={t('runtime.delegations')}
      description={t('runtime.delegationsHint')}
    />
  )

  if (!hasApplication) {
    return (
      <section aria-labelledby="delegation-title" className="space-y-6">
        {header}
        <EmptyState
          icon={<ArrowRightLeftIcon className="size-6" aria-hidden="true" />}
          title={t('runtime.delegationNeedsApp')}
        />
      </section>
    )
  }

  return (
    <section aria-labelledby="delegation-title" className="space-y-6">
      {header}

      <Card>
        <CardHeader><CardTitle>{t('runtime.delegationNew')}</CardTitle></CardHeader>
        <CardContent>
          {choices !== null && choices.length === 0 ? (
            <p className="text-sm text-muted-foreground">{t('runtime.delegationNoChoices')}</p>
          ) : (
            <form onSubmit={(event) => void create(event)} className="space-y-6">
              <fieldset className="space-y-2">
                <legend className="text-sm font-medium">{t('runtime.delegationPickRole')}</legend>
                <div className="flex flex-wrap gap-2" role="radiogroup" aria-label={t('runtime.delegationRole')}>
                  {(choices ?? []).map((choice) => (
                    <button
                      key={choice.role}
                      type="button"
                      role="radio"
                      aria-checked={roleName === choice.role}
                      className={optionClass(roleName === choice.role)}
                      onClick={() => selectRole(choice.role)}
                    >
                      {choice.role}
                    </button>
                  ))}
                </div>
              </fieldset>

              {roleName !== '' && (
                <fieldset className="space-y-2">
                  <legend className="text-sm font-medium">{t('runtime.delegationPickColleague')}</legend>
                  {colleagues.length === 0 ? (
                    <p className="text-sm text-muted-foreground">{t('runtime.delegationNoColleagues')}</p>
                  ) : (
                    <div className="grid gap-2 sm:grid-cols-2 lg:grid-cols-3" role="radiogroup" aria-label={t('runtime.delegate')}>
                      {colleagues.map((person) => (
                        <button
                          key={person.id}
                          type="button"
                          role="radio"
                          aria-checked={delegateId === person.id}
                          className={cn(optionClass(delegateId === person.id), 'flex items-center gap-3')}
                          onClick={() => setDelegateId(person.id)}
                        >
                          <span aria-hidden="true" className="flex size-9 shrink-0 items-center justify-center rounded-full bg-primary/15 text-xs font-semibold text-primary">
                            {delegateId === person.id ? <CheckIcon className="size-4" /> : userInitials(person.displayName)}
                          </span>
                          <span className="min-w-0">
                            <span className="block truncate font-medium">{person.displayName}</span>
                            <span className="block truncate text-xs text-muted-foreground">
                              {[person.username, person.department].filter(Boolean).join(' · ')}
                            </span>
                          </span>
                        </button>
                      ))}
                    </div>
                  )}
                </fieldset>
              )}

              {delegateId !== '' && (
                <fieldset className="space-y-2">
                  <legend className="text-sm font-medium">{t('runtime.delegationPickDates')}</legend>
                  <div className="flex flex-wrap items-end gap-4">
                    <label className="space-y-1.5 text-sm font-medium">
                      <span className="block">{t('runtime.fromDate')}</span>
                      <Input type="date" required value={fromDate} onChange={(event) => setFromDate(event.target.value)} />
                    </label>
                    <label className="space-y-1.5 text-sm font-medium">
                      <span className="block">{t('runtime.toDate')}</span>
                      <Input type="date" required value={toDate} onChange={(event) => setToDate(event.target.value)} />
                    </label>
                    <Button type="submit" loading={busy} disabled={busy}>{t('runtime.delegateAction')}</Button>
                  </div>
                </fieldset>
              )}
            </form>
          )}
        </CardContent>
      </Card>

      {message && <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>}

      {items !== null && items.length === 0 && (
        <EmptyState
          icon={<ArrowRightLeftIcon className="size-6" aria-hidden="true" />}
          title={t('runtime.noDelegations')}
        />
      )}

      {items !== null && items.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('runtime.delegate')}</TableHead>
              <TableHead>{t('runtime.delegationRole')}</TableHead>
              <TableHead>{t('runtime.fromDate')}</TableHead>
              <TableHead>{t('runtime.toDate')}</TableHead>
              <TableHead className="text-end">{t('runtime.revoke')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {items.map((item) => (
              <TableRow key={item.id}>
                <TableCell className="font-medium">{item.delegateName ?? item.delegateId}</TableCell>
                <TableCell>{item.roleName}</TableCell>
                <TableCell className="egx-tabular">{item.fromDate}</TableCell>
                <TableCell className="egx-tabular">{item.toDate}</TableCell>
                <TableCell className="text-end">
                  {item.revokedAt
                    ? <StatusBadge tone="neutral">{t('runtime.revoked')}</StatusBadge>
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
      )}
    </section>
  )
}
