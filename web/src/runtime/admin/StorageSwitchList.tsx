// #503: an Application's Storage Mode switches, each linked to the screen that runs it (#100).
import { useEffect, useState } from 'react'
import { ArrowRightLeftIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Badge } from '../../ui/components/badge'
import { Button } from '../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../ui/components/card'
import { EmptyState } from '../../ui/components/page-header'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '../../ui/components/table'
import type { StorageSwitchState } from './StorageSwitchScreen'

export function StorageSwitchList({ applicationId }: { applicationId: string }) {
  const { t } = useLocale()
  const [items, setItems] = useState<{ entity: string; state: StorageSwitchState }[] | null>(null)
  const [failed, setFailed] = useState(false)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(`/api/admin/storage-switches/${encodeURIComponent(applicationId)}`,
          { credentials: 'same-origin' })
        if (!response.ok) throw new Error(`${response.status}`)
        const body = await response.json() as { items: { entity: string; state: StorageSwitchState }[] }
        if (active) setItems(body.items)
      } catch {
        if (active) setFailed(true)
      }
    })()
    return () => { active = false }
  }, [applicationId])

  return (
    <Card>
      <CardHeader className="border-b border-border pb-3">
        <CardTitle className="flex items-center gap-2">
          <ArrowRightLeftIcon className="size-4 text-primary" aria-hidden="true" />
          <h3 className="text-base font-semibold">{t('storageSwitch.list')}</h3>
        </CardTitle>
      </CardHeader>
      <CardContent className="pt-5">
        {failed && <Alert variant="destructive"><AlertDescription>{t('storageSwitch.loadFailed')}</AlertDescription></Alert>}
        {items === null && !failed && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
        {items?.length === 0 && (
          <EmptyState icon={<ArrowRightLeftIcon className="size-6" aria-hidden="true" />} title={t('storageSwitch.listEmpty')} />
        )}
        {items && items.length > 0 && (
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>{t('studio.entity')}</TableHead>
                <TableHead>{t('storageSwitch.state')}</TableHead>
                <TableHead className="text-end" />
              </TableRow>
            </TableHeader>
            <TableBody>
              {items.map(({ entity, state }) => (
                <TableRow key={entity}>
                  <TableCell className="font-semibold">{entity}</TableCell>
                  <TableCell>
                    <Badge variant={state === 'Done' ? 'success' : 'secondary'}>
                      {t(`storageSwitch.state.${state}` as StringKey)}
                    </Badge>
                  </TableCell>
                  <TableCell className="text-end">
                    <Button asChild size="sm" variant="outline">
                      <a aria-label={`${t('storageSwitch.open')}: ${entity}`}
                        href={`/admin/applications/${encodeURIComponent(applicationId)}/entities/${encodeURIComponent(entity)}/storage-switch`}>
                        {t('storageSwitch.open')}
                      </a>
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </CardContent>
    </Card>
  )
}
