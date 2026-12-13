import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { UserGroupPicker, type DirectoryItem } from './UserGroupPicker'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const items: DirectoryItem[] = [
  { kind: 'user', id: '8d1c2a3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d', displayName: 'Sara Adel', username: 'sara.adel' },
  { kind: 'group', id: 'egx-admins', displayName: 'egx-admins', username: null },
]

test('Picker_searches_directory', async () => {
  const queries: string[] = []
  const picked: DirectoryItem[] = []
  render(
    <LocaleProvider initialLocale="en">
      <UserGroupPicker items={items} loading={false} error={null}
        onQueryChange={query => queries.push(query)} onPick={item => picked.push(item as DirectoryItem)} />
    </LocaleProvider>,
  )

  // Typing reaches the caller, which queries the shared directory route.
  const input = screen.getByRole('searchbox', { name: 'Search users and groups' })
  fireEvent.change(input, { target: { value: 'ad' } })
  expect(queries).toEqual(['ad'])

  // Both kinds render and a pick returns the directory identity.
  expect(screen.getByRole('button', { name: 'Sara Adel (sara.adel)' })).toBeTruthy()
  screen.getByRole('button', { name: 'egx-admins' }).click()
  expect(picked[0]).toMatchObject({ kind: 'group', id: 'egx-admins', displayName: 'egx-admins' })

  // The loading and error states are announced.
  cleanup()
  render(
    <LocaleProvider initialLocale="en">
      <UserGroupPicker items={[]} loading error="Could not search the directory."
        onQueryChange={() => {}} onPick={() => {}} />
    </LocaleProvider>,
  )
  expect(screen.getByRole('status').textContent).toBe('Loading…')
  expect(screen.getByRole('alert').textContent).toBe('Could not search the directory.')
})
