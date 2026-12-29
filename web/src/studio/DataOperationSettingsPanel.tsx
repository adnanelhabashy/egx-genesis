import { useLocale } from '../i18n/LocaleProvider'

export type DataOperationKind = 'sql' | 'oracle-sql' | 'rest' | 'sqlserver' | 'smtp' | 'plugin'

export interface DataOperation {
  dataSource: string
  kind: DataOperationKind
  /** SQL kinds only; a plugin Operation (#468) has none of the kind-specific fields. */
  sql?: string
  /** REST kind (#94): fixed method, path template and fixed query keys with literal or {input} values. */
  method?: string
  path?: string
  query?: Record<string, string>
  /** SMTP kind (#94): recipient, subject and body templates. */
  to?: string
  subject?: string
  body?: string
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

/** Publish refuses another kind's settings on a plugin Operation, so choosing it drops them. */
function withKind(definition: DataOperation, kind: DataOperationKind): DataOperation {
  if (kind !== 'plugin') return { ...definition, kind }
  const { sql: _sql, method: _method, path: _path, query: _query, to: _to, subject: _subject, body: _body, ...shared } = definition
  return { ...shared, kind }
}

export function DataOperationSettingsPanel({ definition, sources, onChange }: DataOperationSettingsPanelProps) {
  const { t } = useLocale()
  const selectsSql = definition.kind === 'sql' || definition.kind === 'oracle-sql' || definition.kind === 'sqlserver'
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
        <span>{t('dataOperation.kind')}</span>
        <select
          aria-label={t('dataOperation.kind')}
          className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground"
          value={definition.kind}
          onChange={(event) => onChange(withKind(definition, event.target.value as DataOperationKind))}
        >
          {(['sql', 'oracle-sql', 'rest', 'sqlserver', 'smtp', 'plugin'] as const).map((kind) => (
            <option key={kind} value={kind}>{kind}</option>
          ))}
        </select>
      </label>
      {definition.kind === 'rest' && (
        <>
          <label className="block space-y-1">
            <span>{t('dataOperation.method')}</span>
            <input
              type="text"
              aria-label={t('dataOperation.method')}
              className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 font-mono text-sm text-foreground"
              value={definition.method ?? ''}
              onChange={(event) => onChange({ ...definition, method: event.target.value })}
            />
          </label>
          <label className="block space-y-1">
            <span>{t('dataOperation.path')}</span>
            <input
              type="text"
              aria-label={t('dataOperation.path')}
              className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 font-mono text-sm text-foreground"
              value={definition.path ?? ''}
              onChange={(event) => onChange({ ...definition, path: event.target.value })}
            />
          </label>
          <label className="block space-y-1">
            <span>{t('dataOperation.query')}</span>
            <textarea
              aria-label={t('dataOperation.query')}
              className="min-h-20 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] p-3 font-mono text-sm text-foreground"
              value={JSON.stringify(definition.query ?? {})}
              onChange={(event) => {
                try {
                  const parsed = JSON.parse(event.target.value)
                  if (parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed)) {
                    onChange({ ...definition, query: parsed })
                  }
                } catch {
                  // An unparsable draft keeps the last valid query; Publish validates the JSON.
                }
              }}
            />
          </label>
        </>
      )}
      {selectsSql && (
        <label className="block space-y-1">
          <span>{t('dataOperation.sql')}</span>
          <textarea
            aria-label={t('dataOperation.sql')}
            className="min-h-28 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] p-3 font-mono text-sm text-foreground"
            value={definition.sql ?? ''}
            onChange={(event) => onChange({ ...definition, sql: event.target.value })}
          />
        </label>
      )}
      {(selectsSql || definition.kind === 'plugin') && (
        <label className="flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={definition.readOnly}
            onChange={(event) => onChange({ ...definition, readOnly: event.target.checked })}
          />
          <span>{t('dataOperation.readOnly')}</span>
        </label>
      )}
      {definition.kind === 'smtp' && (
        <>
          <label className="block space-y-1">
            <span>{t('dataOperation.to')}</span>
            <input
              type="text"
              aria-label={t('dataOperation.to')}
              className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 font-mono text-sm text-foreground"
              value={definition.to ?? ''}
              onChange={(event) => onChange({ ...definition, to: event.target.value })}
            />
          </label>
          <label className="block space-y-1">
            <span>{t('dataOperation.subject')}</span>
            <input
              type="text"
              aria-label={t('dataOperation.subject')}
              className="h-10 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] px-3 text-sm text-foreground"
              value={definition.subject ?? ''}
              onChange={(event) => onChange({ ...definition, subject: event.target.value })}
            />
          </label>
          <label className="block space-y-1">
            <span>{t('dataOperation.body')}</span>
            <textarea
              aria-label={t('dataOperation.body')}
              className="min-h-24 w-full rounded-[var(--radius)] border border-input bg-[var(--input-bg)] p-3 text-sm text-foreground"
              value={definition.body ?? ''}
              onChange={(event) => onChange({ ...definition, body: event.target.value })}
            />
          </label>
        </>
      )}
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
