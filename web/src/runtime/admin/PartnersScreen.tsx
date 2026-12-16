// #243: an Admin lists Partners and creates a Partner with its first Partner Administrator.
// The server authorises and audits every call; a 403 hides the form and list.
import { useCallback, useEffect, useState } from 'react'
import { Building2Icon, PlusIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { Input } from '../../ui/components/input'
import { EmptyState, PageHeader } from '../../ui/components/page-header'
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

type Partner = {
  id: string
  name: string
  administratorEmail: string | null
}

export interface PartnersScreenProps {
  canAdminister: boolean
}

const EMAIL_PATTERN = /^[^@\s]+@[^@\s]+\.[^@\s]+$/

export default function PartnersScreen({ canAdminister }: PartnersScreenProps) {
  const { t } = useLocale()
  const [partners, setPartners] = useState<Partner[] | null>(null)
  const [name, setName] = useState('')
  const [email, setEmail] = useState('')
  const [error, setError] = useState<{ key: StringKey; status?: number } | null>(null)
  const [forbidden, setForbidden] = useState(false)

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/admin/partners', { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) {
        setError({ key: 'partners.loadFailed', status: response.status })
        return
      }
      const body = await response.json() as { items: Partner[] }
      setError(null)
      setPartners(body.items)
    } catch {
      setError({ key: 'partners.loadFailed' })
    }
  }, [])

  useEffect(() => { if (canAdminister) void load() }, [canAdminister, load])

  if (!canAdminister || forbidden) {
    return <Alert variant="destructive"><AlertDescription>{t('partners.noPermission')}</AlertDescription></Alert>
  }

  const create = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    setError(null)
    try {
      const response = await adminWrite('POST', '/api/admin/partners', {
        name: name.trim(),
        administratorEmail: email.trim(),
      })
      if (response.status === 403) { setForbidden(true); return }
      if (response.status === 409) { setError({ key: 'partners.emailTaken' }); return }
      if (response.status === 502) { setError({ key: 'admin.keycloakUnavailable' }); return }
      if (!response.ok) { setError({ key: 'partners.createFailed' }); return }
      setName('')
      setEmail('')
      await load()
    } catch {
      setError({ key: 'partners.createFailed' })
    }
  }

  return (
    <section aria-labelledby="partners-title" className="space-y-6">
      <PageHeader
        headingId="partners-title"
        eyebrow={t('admin.title')}
        title={t('partners.title')}
      />

      {error && (
        <Alert variant="destructive">
          <AlertDescription>
            {t(error.key)}{error.status !== undefined ? ` (${error.status}).` : ''}
          </AlertDescription>
        </Alert>
      )}

      <Card>
        <CardHeader className="border-b border-border pb-3">
          <CardTitle className="text-sm font-semibold">{t('partners.create')}</CardTitle>
        </CardHeader>
        <CardContent className="pt-5">
          <form onSubmit={event => void create(event)} className="grid items-end gap-4 sm:grid-cols-[1fr_1fr_auto]">
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('admin.name')}</span>
              <Input value={name} onChange={event => setName(event.target.value)} required />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('partners.administratorEmail')}</span>
              <Input type="email" value={email} onChange={event => setEmail(event.target.value)} required />
            </label>
            <Button type="submit" disabled={!name.trim() || !EMAIL_PATTERN.test(email.trim())}>
              <PlusIcon className="size-4" aria-hidden="true" />
              <span>{t('partners.create')}</span>
            </Button>
          </form>
        </CardContent>
      </Card>

      {partners === null && !error && (
        <Card>
          <CardContent className="space-y-3 pt-6">
            <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
            <Skeleton aria-hidden="true" className="h-10 w-full" />
            <Skeleton aria-hidden="true" className="h-10 w-full" />
          </CardContent>
        </Card>
      )}
      {partners?.length === 0 && (
        <EmptyState
          icon={<Building2Icon className="size-6" aria-hidden="true" />}
          title={t('partners.empty')}
        />
      )}
      {partners && partners.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('admin.name')}</TableHead>
              <TableHead>{t('partners.administrator')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {partners.map(partner => (
              <TableRow key={partner.id}>
                <TableCell>
                  <a
                    className="font-semibold text-primary underline-offset-4 hover:underline"
                    href={`/admin/partners/${encodeURIComponent(partner.id)}`}
                  >{partner.name}</a>
                </TableCell>
                <TableCell className="text-muted-foreground">{partner.administratorEmail}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}
