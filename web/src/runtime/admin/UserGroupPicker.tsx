// #215: the Admin screens pick people by directory search, never by raw GUID. The picker
// is presentational; the caller owns the query (useDirectorySearch) and the grant calls.
import { useLocale } from '../../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../../ui/components/alert'
import { Button } from '../../ui/components/button'
import { Input } from '../../ui/components/input'

export type DirectoryItem = {
  kind: 'user' | 'group'
  id: string
  displayName: string
  username?: string | null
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
      <Input
        type="search"
        aria-label={t('admin.search')}
        placeholder={t('admin.search')}
        onChange={event => props.onQueryChange(event.target.value)}
      />
      {props.loading && <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>}
      {props.error && <Alert variant="destructive"><AlertDescription>{props.error}</AlertDescription></Alert>}
      <ul className="grid gap-2 sm:grid-cols-2 lg:grid-cols-3">
        {props.items.map(item => (
          <li key={`${item.kind}:${item.id}`}>
            <Button type="button" variant="outline" className="h-auto min-h-10 w-full justify-start whitespace-normal py-2 text-start"
              onClick={() => props.onPick(item)}>
              {item.displayName}{item.username ? ` (${item.username})` : ''}
            </Button>
          </li>
        ))}
      </ul>
    </div>
  )
}
