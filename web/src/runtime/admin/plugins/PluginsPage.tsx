// #163 / ADR-0056: Code Plugins installed in the platform image, enabled or disabled per
// Application. The server decides authorization and writes the audit row with the change.
import { useState } from 'react'
import { KeyIcon } from 'lucide-react'
import { useLocale } from '../../../i18n/LocaleProvider'
import { Button } from '../../../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../../../ui/components/card'
import { EmptyState } from '../../../ui/components/page-header'
import { StatusBadge } from '../../../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../../../ui/components/table'

export type PluginRow = {
  id: string
  version: string
  licence: string
  enabled: boolean
}

export type PluginsPageProps = {
  applicationId: string
  plugins: PluginRow[]
  onToggle: (pluginId: string, enabled: boolean) => Promise<void>
}

export function PluginsPage({ applicationId, plugins, onToggle }: PluginsPageProps) {
  const { t } = useLocale()
  const [busy, setBusy] = useState<string | null>(null)
  const titleId = `admin-plugins-title-${applicationId}`

  const toggle = async (plugin: PluginRow) => {
    setBusy(plugin.id)
    try {
      await onToggle(plugin.id, !plugin.enabled)
    } finally {
      setBusy(null)
    }
  }

  return (
    <Card>
      <CardHeader className="border-b border-border pb-3">
        <CardTitle className="flex items-center gap-2">
          <KeyIcon className="size-4 text-primary" aria-hidden="true" />
          <h3 id={titleId} className="text-base font-semibold">{t('admin.plugins')}</h3>
        </CardTitle>
      </CardHeader>
      <CardContent className="space-y-4 pt-5">
        {plugins.length === 0 && (
          <EmptyState
            icon={<KeyIcon className="size-6" aria-hidden="true" />}
            title={t('admin.noPlugins')}
          />
        )}
        {plugins.length > 0 && (
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>{t('admin.pluginId')}</TableHead>
                <TableHead>{t('admin.pluginVersion')}</TableHead>
                <TableHead>{t('admin.pluginLicence')}</TableHead>
                <TableHead>{t('admin.pluginStatus')}</TableHead>
                <TableHead className="text-end" />
              </TableRow>
            </TableHeader>
            <TableBody>
              {plugins.map(plugin => (
                <TableRow key={plugin.id}>
                  <TableCell className="font-mono text-xs font-medium">{plugin.id}</TableCell>
                  <TableCell className="egx-tabular">{plugin.version}</TableCell>
                  <TableCell>{plugin.licence}</TableCell>
                  <TableCell>
                    <StatusBadge tone={plugin.enabled ? 'success' : 'neutral'}>
                      {plugin.enabled ? t('admin.pluginEnabled') : t('admin.pluginDisabled')}
                    </StatusBadge>
                  </TableCell>
                  <TableCell className="text-end">
                    <Button
                      type="button"
                      size="sm"
                      variant={plugin.enabled ? 'outline' : 'default'}
                      disabled={busy === plugin.id}
                      aria-label={`${plugin.enabled ? t('admin.disable') : t('admin.enable')} ${plugin.id}`}
                      onClick={() => void toggle(plugin)}
                    >
                      {plugin.enabled ? t('admin.disable') : t('admin.enable')}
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

export default PluginsPage
