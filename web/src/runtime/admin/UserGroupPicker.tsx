// #215: the Admin screens pick people by directory search, never by raw GUID. The picker
// is presentational; the caller owns the query (useDirectorySearch) and the grant calls.
import { SearchIcon, UserIcon, UsersIcon } from 'lucide-react'
import { useLocale } from '../../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Input } from '../../ui/components/input'

export type DirectoryItem = {
  kind: 'user' | 'group'
  id: string
  displayName: string
  username?: string | null
  department?: string | null
}

type UserGroupPickerProps = {
  items: DirectoryItem[]
  loading: boolean
  error: string | null
  onQueryChange: (query: string) => void
  onPick: (item: { kind: 'user' | 'group'; id: string; displayName: string }) => void
}

export function UserGroupPicker(props: UserGroupPickerProps) {
  const { t } = useLocale()
  return (
    <div className="egx-picker space-y-3">
      <div className="relative">
        <SearchIcon className="pointer-events-none absolute start-3 top-1/2 size-4 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
        <Input
          type="search"
          aria-label={t('admin.search')}
          placeholder={t('admin.search')}
          className="ps-9"
          onChange={event => props.onQueryChange(event.target.value)}
        />
      </div>
      {props.loading && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
      {props.error && <Alert variant="destructive"><AlertDescription>{props.error}</AlertDescription></Alert>}
      {props.items.length > 0 && (
        <ul className="grid gap-2 sm:grid-cols-2 lg:grid-cols-3">
          {props.items.map(item => (
            <li key={`${item.kind}:${item.id}`}>
              <Button type="button" variant="outline" className="h-auto min-h-10 w-full justify-start gap-2 whitespace-normal py-2 text-start"
                onClick={() => props.onPick(item)}>
                {item.kind === 'group'
                  ? <UsersIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
                  : <UserIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />}
                <span>
                  {item.displayName}{item.username ? ` (${item.username})` : ''}
                  {item.department && <span className="block text-xs text-muted-foreground">{item.department}</span>}
                </span>
              </Button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
