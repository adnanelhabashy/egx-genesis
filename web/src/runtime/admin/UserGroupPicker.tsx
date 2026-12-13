// #215: the Admin screens pick people by directory search, never by raw GUID. The picker
// is presentational; the caller owns the query (useDirectorySearch) and the grant calls.
import { useLocale } from '../../i18n/LocaleProvider'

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
    <div className="egx-picker">
      <input type="search" aria-label={t('admin.search')} onChange={event => props.onQueryChange(event.target.value)} />
      {props.loading && <p role="status">{t('common.loading')}</p>}
      {props.error && <p role="alert">{props.error}</p>}
      <ul>
        {props.items.map(item => (
          <li key={`${item.kind}:${item.id}`}>
            <button type="button" onClick={() => props.onPick(item)}>
              {item.displayName}{item.username ? ` (${item.username})` : ''}
            </button>
          </li>
        ))}
      </ul>
    </div>
  )
}
