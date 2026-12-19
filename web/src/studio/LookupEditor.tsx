import { Trash2Icon } from 'lucide-react'
import type { LookupInputDraft } from '../forms/lookup'
import { useLocale } from '../i18n/LocaleProvider'
import { Button } from '../ui/components/button'
import { Input } from '../ui/components/input'

export type { LookupInputDraft }

export interface LookupEditorProps {
  inputs: LookupInputDraft[]
  fields: ReadonlyArray<{ key: string; type: string }>
  onChange: (inputs: LookupInputDraft[]) => void
}

const TYPES = ['string', 'number', 'boolean'] as const

const selectClass =
  'h-10 rounded-lg border border-[var(--control-border)] bg-background px-3 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]'

/** #159: one row per Lookup input; a Creator maps each to a Form field or a constant. */
export function LookupEditor({ inputs, fields, onChange }: LookupEditorProps) {
  const { t } = useLocale()

  function update(index: number, patch: Partial<LookupInputDraft>) {
    onChange(inputs.map((input, position) => position === index ? { ...input, ...patch } : input))
  }

  function changeFrom(index: number, from: LookupInputDraft['from']) {
    const current = inputs[index]
    const source = from === 'constant'
      ? ''
      : fields.some((field) => field.key === current.source)
        ? current.source
        : fields[0]?.key ?? ''
    update(index, { from, source })
  }

  return (
    <div className="space-y-3" data-lookup-editor>
      <div>
        <h3 className="text-sm font-semibold">{t('lookupEditor.title')}</h3>
        {inputs.length === 0 && (
          <p className="text-xs text-muted-foreground">{t('lookupEditor.noInputs')}</p>
        )}
      </div>
      {inputs.map((input, index) => {
        const row = index + 1
        return (
          <div key={index} className="grid items-end gap-3 sm:grid-cols-2 lg:grid-cols-[1fr_1fr_1fr_1fr_auto]">
            <label className="flex flex-col gap-1.5 text-sm font-medium">
              <span>{t('lookupEditor.name')} {row}</span>
              <Input
                aria-label={`${t('lookupEditor.name')} ${row}`}
                value={input.name}
                onChange={(event) => update(index, { name: event.target.value })}
              />
            </label>
            <label className="flex flex-col gap-1.5 text-sm font-medium">
              <span>{t('lookupEditor.from')} {row}</span>
              <select
                aria-label={`${t('lookupEditor.from')} ${row}`}
                className={selectClass}
                value={input.from}
                onChange={(event) => changeFrom(index, event.target.value as LookupInputDraft['from'])}
              >
                <option value="field">{t('lookupEditor.field')}</option>
                <option value="constant">{t('lookupEditor.constant')}</option>
              </select>
            </label>
            {input.from === 'field' ? (
              <label className="flex flex-col gap-1.5 text-sm font-medium">
                <span>{t('lookupEditor.source')} {row}</span>
                <select
                  aria-label={`${t('lookupEditor.source')} ${row}`}
                  className={selectClass}
                  value={input.source}
                  onChange={(event) => update(index, { source: event.target.value })}
                >
                  <option value="">—</option>
                  {fields.map((field) => (
                    <option key={field.key} value={field.key}>{field.key}</option>
                  ))}
                </select>
              </label>
            ) : (
              <label className="flex flex-col gap-1.5 text-sm font-medium">
                <span>{t('lookupEditor.constantValue')} {row}</span>
                <Input
                  aria-label={`${t('lookupEditor.constantValue')} ${row}`}
                  value={input.source}
                  onChange={(event) => update(index, { source: event.target.value })}
                />
              </label>
            )}
            <label className="flex flex-col gap-1.5 text-sm font-medium">
              <span>{t('lookupEditor.type')} {row}</span>
              <select
                aria-label={`${t('lookupEditor.type')} ${row}`}
                className={selectClass}
                value={input.type}
                onChange={(event) => update(index, { type: event.target.value })}
              >
                {TYPES.map((type) => <option key={type} value={type}>{type}</option>)}
              </select>
            </label>
            <Button
              type="button"
              variant="outline"
              size="icon"
              aria-label={`${t('lookupEditor.remove')} ${row}`}
              onClick={() => onChange(inputs.filter((_, position) => position !== index))}
            >
              <Trash2Icon className="size-4" aria-hidden="true" />
            </Button>
          </div>
        )
      })}
      <Button
        type="button"
        variant="outline"
        onClick={() => onChange([...inputs, {
          name: '', from: 'field', source: fields[0]?.key ?? '', type: 'string',
        }])}
      >
        {t('lookupEditor.add')}
      </Button>
    </div>
  )
}
