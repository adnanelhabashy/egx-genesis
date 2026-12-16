import { useLocale } from '../i18n/LocaleProvider'

export interface DataOperation {
  dataSource: string
  kind: 'sql' | 'oracle-sql'
  sql: string
  inputs: Array<{ name: string; type: string }>
  outputs: Array<{ name: string; type: string; column: string }>
  readOnly: boolean
  idempotent: boolean
  timeoutSeconds: number
  maxRows: number
}

export interface DataOperationSettingsPanelProps {
  definition: DataOperation
  sources: Array<{ key: string; mode: 'test' | 'production'; writable: boolean }>
  onChange(next: DataOperation): void
}

export function DataOperationSettingsPanel({ definition, sources, onChange }: DataOperationSettingsPanelProps) {
  const { t } = useLocale()
  return (
    <fieldset aria-label={t('dataOperation.settings')} className="space-y-3">
      <label className="block space-y-1">
        <span>{t('dataOperation.dataSource')}</span>
        <select
          aria-label={t('dataOperation.dataSource')}
          className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground"
          value={definition.dataSource}
          onChange={(event) => onChange({ ...definition, dataSource: event.target.value })}
        >
          {sources.map((source) => (
            <option key={source.key} value={source.key}>{source.key} ({source.mode})</option>
          ))}
        </select>
      </label>
      <label className="block space-y-1">
        <span>{t('dataOperation.sql')}</span>
        <textarea
          aria-label={t('dataOperation.sql')}
          className="min-h-28 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] p-3 font-mono text-sm text-foreground"
          value={definition.sql}
          onChange={(event) => onChange({ ...definition, sql: event.target.value })}
        />
      </label>
      <label className="flex items-center gap-2 text-sm">
        <input
          type="checkbox"
          checked={definition.readOnly}
          onChange={(event) => onChange({ ...definition, readOnly: event.target.checked })}
        />
        <span>{t('dataOperation.readOnly')}</span>
      </label>
      <label className="block space-y-1">
        <span>{t('dataOperation.timeout')}</span>
        <input
          type="number"
          aria-label={t('dataOperation.timeout')}
          min={1}
          max={60}
          value={definition.timeoutSeconds}
          onChange={(event) => onChange({ ...definition, timeoutSeconds: Number(event.target.value) })}
        />
      </label>
      <label className="block space-y-1">
        <span>{t('dataOperation.maxRows')}</span>
        <input
          type="number"
          aria-label={t('dataOperation.maxRows')}
          min={1}
          max={5000}
          value={definition.maxRows}
          onChange={(event) => onChange({ ...definition, maxRows: Number(event.target.value) })}
        />
      </label>
    </fieldset>
  )
}
