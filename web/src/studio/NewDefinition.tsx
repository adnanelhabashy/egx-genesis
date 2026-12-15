import { useState, type FormEvent } from 'react'
import { useLocale } from '../i18n/LocaleProvider'
import { Button } from '../ui/components/button'
import { Input } from '../ui/components/input'

// The kinds a Creator starts from the Studio list; Workflows are drawn in Elsa Studio.
export const creatableKinds = ['DataModel', 'Form', 'RolePermissions', 'EntryPoint', 'Endpoint', 'Rule', 'Page', 'Theme', 'Menu', 'Workflow'] as const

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
      <label className="flex min-w-44 flex-col gap-1 text-sm font-medium">
        {t('studio.kind')}
        <select value={kind} onChange={(event) => setKind(event.target.value)}
          className="h-9 rounded-md border border-input bg-background px-3 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50">
          {creatableKinds.map((option) => (
            <option key={option} value={option}>{t(`studio.kind.${option}` as never)}</option>
          ))}
        </select>
      </label>
      {!noKey && (
        <label className="flex min-w-56 flex-1 flex-col gap-1 text-sm font-medium">
          {t('studio.key')}
          <Input value={key} onChange={(event) => setKey(event.target.value)} placeholder="invoice"
            aria-invalid={trimmed !== '' && !valid} />
        </label>
      )}
      <Button type="submit" disabled={!valid || (!noKey && trimmed === '')}>
        {t(kind === 'Workflow' ? 'studio.openElsa' : 'studio.create')}
      </Button>
    </form>
  )
}
