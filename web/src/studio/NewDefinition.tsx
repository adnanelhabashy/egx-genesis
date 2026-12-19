import { useState, type FormEvent } from 'react'
import { ExternalLinkIcon, PlusIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { Button } from '../ui/components/button'
import { Input } from '../ui/components/input'

// The kinds a Creator starts from the Studio list; Workflows are drawn in Elsa Studio.
export const creatableKinds = ['DataModel', 'Form', 'RolePermissions', 'EntryPoint', 'Endpoint', 'Rule', 'Page', 'Theme', 'Menu', 'Lookup', 'Workflow'] as const

// The Runtime reads exactly one Theme and one Menu per Application, under these keys.
const fixedKeys: Record<string, string> = { Theme: 'theme', Menu: 'menu' }

const KEY_PATTERN = /^[a-z0-9][a-z0-9._-]*$/i

/** Kind + key → opens the editor for a new Definition (its Draft is saved from there). */
export default function NewDefinition({ open }: { open: (kind: string, key: string) => void }) {
  const { t } = useLocale()
  const [kind, setKind] = useState<string>(creatableKinds[0])
  const [key, setKey] = useState('')
  const trimmed = key.trim()
  const fixed = fixedKeys[kind]
  const noKey = kind === 'Workflow' || fixed !== undefined
  const valid = noKey || KEY_PATTERN.test(trimmed)

  function submit(event: FormEvent) {
    event.preventDefault()
    if (valid) open(kind, fixed ?? trimmed)
  }

  return (
    <form onSubmit={submit} className="flex flex-wrap items-end gap-3" aria-label={t('studio.newDefinition')}>
      <label className="flex min-w-48 flex-col gap-1.5 text-sm font-medium">
        <span>{t('studio.kind')}</span>
        <select
          value={kind}
          onChange={(event) => setKind(event.target.value)}
          className="h-10 rounded-lg border border-[var(--control-border)] bg-background px-3 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
        >
          {creatableKinds.map((option) => (
            <option key={option} value={option}>{t(`studio.kind.${option}` as never)}</option>
          ))}
        </select>
      </label>
      {!noKey && (
        <label className="flex min-w-56 flex-1 flex-col gap-1.5 text-sm font-medium">
          <span>{t('studio.key')}</span>
          <Input
            value={key}
            onChange={(event) => setKey(event.target.value)}
            placeholder="invoice"
            className="font-mono text-sm"
            aria-invalid={trimmed !== '' && !valid}
          />
        </label>
      )}
      <Button type="submit" disabled={!valid || (!noKey && trimmed === '')}>
        {kind === 'Workflow'
          ? <ExternalLinkIcon className="size-4" aria-hidden="true" />
          : <PlusIcon className="size-4" aria-hidden="true" />}
        <span>{t(kind === 'Workflow' ? 'studio.openElsa' : 'studio.create')}</span>
      </Button>
    </form>
  )
}
