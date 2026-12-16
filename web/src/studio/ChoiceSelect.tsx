import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '../ui/components/select'
import { cn } from '../ui/lib/utils'

export interface ChoiceOption { value: string; label: string }

export interface ChoiceSelectProps {
  id: string
  label: string
  value: string
  options: ChoiceOption[]
  onChange: (value: string) => void
  placeholder?: string
  disabled?: boolean
  className?: string
}

/** The app's own dropdown for a short fixed list (replaces the browser's native select). */
export function ChoiceSelect({ id, label, value, options, onChange, placeholder, disabled, className }: ChoiceSelectProps) {
  return (
    <Select value={value === '' ? undefined : value} onValueChange={onChange} disabled={disabled}>
      <SelectTrigger id={id} aria-label={label} className={cn('min-w-44', className)}>
        <SelectValue placeholder={placeholder} />
      </SelectTrigger>
      <SelectContent>
        {options.map((option) => (
          <SelectItem key={option.value} value={option.value}>{option.label}</SelectItem>
        ))}
      </SelectContent>
    </Select>
  )
}
