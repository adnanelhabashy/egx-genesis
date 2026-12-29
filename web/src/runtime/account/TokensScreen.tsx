// Personal API Tokens (#244): list with last-used time, create dialog showing the secret once,
// and owner/Admin revoke. Create and revoke send the BFF's X-CSRF-Token and surface MFA and
// limit refusals in both languages.
import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { CheckIcon, CopyIcon, KeyRoundIcon, PlusIcon } from 'lucide-react'
import { csrfToken } from '../../csrf'
import { formatDate } from '../../i18n/format'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Badge } from '../../ui/components/badge'
import { Button } from '../../ui/components/button'
import { Card, CardContent } from '../../ui/components/card'
import { Checkbox } from '../../ui/components/checkbox'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
} from '../../ui/components/dialog'
import { Input } from '../../ui/components/input'
import { EmptyState, PageHeader } from '../../ui/components/page-header'
import { Skeleton } from '../../ui/components/skeleton'
import { StatusBadge } from '../../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../ui/components/table'

interface TokensScreenProps {
  canAdminister: boolean
}

interface TokenSummary {
  id: string
  name: string
  scopes: string[]
  lastUsedAt: string | null
  expiresAt: string
  createdAt: string
  revokedAt: string | null
}

interface CreatedToken {
  id: string
  name: string
  token: string
  scopes: string[]
  expiresAt: string
}

const SCOPE_OPTIONS: readonly { name: string; hintKey: StringKey }[] = [
  { name: 'records:read', hintKey: 'tokens.scopeReadHint' },
  { name: 'records:write', hintKey: 'tokens.scopeWriteHint' },
]

const ERROR_KEYS: Record<string, StringKey> = {
  mfa_required: 'tokens.mfaRequired',
  token_cannot_manage_tokens: 'tokens.tokenCannotManage',
  token_limit_reached: 'tokens.limitReached',
  invalid_token_request: 'tokens.invalidRequest',
}

async function errorKey(response: Response, fallback: StringKey): Promise<StringKey> {
  if (response.status === 401) return 'runtime.signIn'
  const body: unknown = await response.json().catch(() => null)
  const code = typeof body === 'object' && body !== null && 'error' in body ? String(body.error) : ''
  return ERROR_KEYS[code] ?? fallback
}

export default function TokensScreen({ canAdminister }: TokensScreenProps) {
  const { t, locale } = useLocale()
  const [tokens, setTokens] = useState<TokenSummary[] | null>(null)
  const [message, setMessage] = useState<StringKey | null>(null)
  const [busy, setBusy] = useState(false)
  const [createOpen, setCreateOpen] = useState(false)
  const [name, setName] = useState('')
  const [lifetimeDays, setLifetimeDays] = useState('90')
  const [scopes, setScopes] = useState<string[]>(['records:read'])
  const [created, setCreated] = useState<CreatedToken | null>(null)
  const [copied, setCopied] = useState(false)
  const [confirmRevokeId, setConfirmRevokeId] = useState<string | null>(null)

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/account/tokens', { credentials: 'same-origin' })
      if (!response.ok) {
        setMessage(await errorKey(response, 'tokens.loadFailed'))
        return
      }
      setTokens(await response.json() as TokenSummary[])
      setMessage(null)
    } catch {
      setMessage('tokens.loadFailed')
    }
  }, [])

  useEffect(() => { void load() }, [load])

  const toggleScope = (scope: string, checked: boolean) => {
    setScopes((current) => checked ? [...current, scope] : current.filter((item) => item !== scope))
  }

  const create = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault()
    setBusy(true)
    setMessage(null)
    try {
      const response = await fetch('/api/account/tokens', {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ name: name.trim(), lifetimeDays: Number(lifetimeDays), scopes }),
      })
      if (!response.ok) {
        setMessage(await errorKey(response, 'tokens.createFailed'))
        return
      }
      setCreated(await response.json() as CreatedToken)
      setCopied(false)
      setName('')
      setLifetimeDays('90')
      setScopes(['records:read'])
      await load()
    } catch {
      setMessage('tokens.createFailed')
    } finally {
      setBusy(false)
    }
  }

  const revoke = async (id: string) => {
    setBusy(true)
    setMessage(null)
    try {
      const response = await fetch(`/api/account/tokens/${encodeURIComponent(id)}`, {
        method: 'DELETE',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (!response.ok) {
        setMessage(await errorKey(response, 'tokens.revokeFailed'))
        return
      }
      setConfirmRevokeId(null)
      await load()
    } catch {
      setMessage('tokens.revokeFailed')
    } finally {
      setBusy(false)
    }
  }

  const copyCreated = async () => {
    if (!created) return
    try {
      await navigator.clipboard.writeText(created.token)
      setCopied(true)
    } catch {
      // The read-only input still lets the user select and copy manually.
    }
  }

  return (
    <section aria-labelledby="tokens-title" className="space-y-6">
      <PageHeader
        headingId="tokens-title"
        eyebrow={t('runtime.nav.workspace')}
        title={t('tokens.title')}
        description={t('tokens.description')}
        actions={(
          <Dialog open={createOpen} onOpenChange={(open) => { setCreateOpen(open); if (!open) setCreated(null) }}>
            <DialogTrigger asChild>
              <Button>
                <PlusIcon className="size-4" aria-hidden="true" />
                <span>{t('tokens.create')}</span>
              </Button>
            </DialogTrigger>
            <DialogContent>
              <DialogHeader>
                <DialogTitle>{t('tokens.create')}</DialogTitle>
                <DialogDescription>{t('tokens.createdOnce')}</DialogDescription>
              </DialogHeader>
              {created ? (
                <div className="space-y-4">
                  <Alert variant="success"><AlertDescription role="status">{t('tokens.createdOnce')}</AlertDescription></Alert>
                  <div className="flex items-center gap-2">
                    <Input readOnly value={created.token} aria-label={t('tokens.title')} className="font-mono text-xs" />
                    <Button type="button" variant="outline" onClick={() => void copyCreated()}>
                      {copied ? <CheckIcon className="size-4" aria-hidden="true" /> : <CopyIcon className="size-4" aria-hidden="true" />}
                      <span>{copied ? t('tokens.copied') : t('tokens.copy')}</span>
                    </Button>
                  </div>
                  <DialogFooter>
                    <Button type="button" onClick={() => { setCreateOpen(false); setCreated(null) }}>{t('tokens.done')}</Button>
                  </DialogFooter>
                </div>
              ) : (
                <form onSubmit={(event) => void create(event)} className="space-y-4">
                  <label className="block space-y-1.5 text-sm font-medium">
                    <span>{t('tokens.name')}</span>
                    <Input required maxLength={100} placeholder={t('tokens.namePlaceholder')}
                      value={name} onChange={(event) => setName(event.target.value)} />
                  </label>
                  <label className="block space-y-1.5 text-sm font-medium">
                    <span>{t('tokens.lifetimeDays')}</span>
                    <Input type="number" min={1} max={365} required value={lifetimeDays}
                      onChange={(event) => setLifetimeDays(event.target.value)} />
                  </label>
                  <fieldset className="space-y-2">
                    <legend className="text-sm font-medium">{t('tokens.scopes')}</legend>
                    {SCOPE_OPTIONS.map(({ name: scope, hintKey }) => {
                      const hintId = `token-scope-${scope.replace(':', '-')}-hint`
                      return (
                        <div key={scope} className="space-y-1">
                          <label className="flex items-center gap-2 text-sm">
                            <Checkbox checked={scopes.includes(scope)} aria-describedby={hintId}
                              onCheckedChange={(checked) => toggleScope(scope, checked === true)} />
                            <span className="font-mono text-xs">{scope}</span>
                          </label>
                          <p id={hintId} className="ps-6 text-xs text-muted-foreground">{t(hintKey)}</p>
                        </div>
                      )
                    })}
                  </fieldset>
                  <DialogFooter>
                    <Button type="submit" loading={busy} disabled={busy || scopes.length === 0}>{t('tokens.create')}</Button>
                  </DialogFooter>
                </form>
              )}
            </DialogContent>
          </Dialog>
        )}
      />

      {canAdminister && (
        <Alert variant="info">
          <AlertDescription>{t('tokens.adminNotice')}</AlertDescription>
        </Alert>
      )}
      {message && <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>}

      {tokens === null && message === null && (
        <Card>
          <CardContent className="space-y-3 pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
            <Skeleton aria-hidden="true" className="h-10 w-5/6" />
          </CardContent>
        </Card>
      )}

      {tokens?.length === 0 && (
        <EmptyState
          icon={<KeyRoundIcon className="size-6" aria-hidden="true" />}
          title={t('tokens.empty')}
        />
      )}

      {tokens && tokens.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('tokens.name')}</TableHead>
              <TableHead>{t('tokens.scopes')}</TableHead>
              <TableHead>{t('tokens.status')}</TableHead>
              <TableHead>{t('tokens.lastUsed')}</TableHead>
              <TableHead>{t('tokens.created')}</TableHead>
              <TableHead>{t('tokens.expires')}</TableHead>
              <TableHead className="text-end">{t('tokens.actions')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {tokens.map((token) => {
              const expired = new Date(token.expiresAt) <= new Date()
              const status: StringKey = token.revokedAt ? 'tokens.revoked' : expired ? 'tokens.expired' : 'tokens.active'
              const tone = token.revokedAt ? 'neutral' : expired ? 'warning' : 'success'
              return (
                <TableRow key={token.id}>
                  <TableCell className="font-semibold">{token.name}</TableCell>
                  <TableCell>
                    <Badge variant="outline" className="font-mono text-xs">
                      {token.scopes.join(', ')}
                    </Badge>
                  </TableCell>
                  <TableCell>
                    <StatusBadge tone={tone}>{t(status)}</StatusBadge>
                  </TableCell>
                  <TableCell className="egx-tabular text-xs text-muted-foreground">
                    {token.lastUsedAt ? formatDate(locale, token.lastUsedAt) : t('tokens.neverUsed')}
                  </TableCell>
                  <TableCell className="egx-tabular text-xs text-muted-foreground">
                    {formatDate(locale, token.createdAt)}
                  </TableCell>
                  <TableCell className="egx-tabular text-xs text-muted-foreground">
                    {formatDate(locale, token.expiresAt)}
                  </TableCell>
                  <TableCell className="text-end">
                    {token.revokedAt ? null : confirmRevokeId === token.id ? (
                      <div className="inline-flex items-center gap-2">
                        <Button size="sm" variant="destructive" disabled={busy}
                          onClick={() => void revoke(token.id)}>{t('tokens.revokeConfirm')}</Button>
                        <Button size="sm" variant="ghost" disabled={busy}
                          onClick={() => setConfirmRevokeId(null)}>{t('tokens.cancel')}</Button>
                      </div>
                    ) : (
                      <Button size="sm" variant="outline" disabled={busy || expired}
                        onClick={() => setConfirmRevokeId(token.id)}>{t('tokens.revoke')}</Button>
                    )}
                  </TableCell>
                </TableRow>
              )
            })}
          </TableBody>
        </Table>
      )}
    </section>
  )
}
