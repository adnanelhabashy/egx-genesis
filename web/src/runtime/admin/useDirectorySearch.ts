// #215: the shared directory query behind every Admin picker.
import { useState } from 'react'
import type { StringKey } from '../../i18n/strings'
import type { DirectoryItem } from './UserGroupPicker'

export type DirectorySearch = {
  items: DirectoryItem[]
  loading: boolean
  error: StringKey | null
  search: (query: string) => Promise<void>
}

/** The shared directory query behind every Admin picker (#215): two characters minimum,
 * the server's take cap, and the bilingual failure message. */
export function useDirectorySearch(): DirectorySearch {
  const [items, setItems] = useState<DirectoryItem[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<StringKey | null>(null)

  const search = async (query: string) => {
    const trimmed = query.trim()
    setError(null)
    if (trimmed.length < 2) {
      setItems([])
      return
    }
    setLoading(true)
    try {
      const response = await fetch(
        `/api/admin/directory?q=${encodeURIComponent(trimmed)}&take=20`,
        { credentials: 'same-origin' })
      if (!response.ok) {
        setError('admin.searchFailed')
        return
      }
      const body = await response.json() as { items: DirectoryItem[] }
      setItems(body.items)
    } catch {
      setError('admin.searchFailed')
    } finally {
      setLoading(false)
    }
  }

  return { items, loading, error, search }
}
