import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { NotificationsBell, type NotificationItem } from './Notifications'
import RuntimeApp from './RuntimeApp'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  window.history.replaceState(null, '', '/runtime.html')
})

const notifications: NotificationItem[] = [
  {
    id: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
    kind: 'task.assigned',
    message: 'You have a new task.',
    link: '/tasks/1',
    createdAt: '2026-12-11T09:00:00Z',
    readAt: null,
  },
  {
    id: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
    kind: 'draft.review',
    message: 'A Draft is waiting for your review.',
    link: '/review',
    createdAt: '2026-12-10T09:00:00Z',
    readAt: '2026-12-10T10:00:00Z',
  },
]

test('Notifications_bell_lists_only_the_server_message_and_link', () => {
  const opened: NotificationItem[] = []
  const read: string[] = []
  render(
    <LocaleProvider initialLocale="en">
      <NotificationsBell
        items={notifications}
        unreadCount={1}
        onOpen={(item) => opened.push(item)}
        onMarkRead={(id) => read.push(id)}
      />
    </LocaleProvider>,
  )

  const bell = screen.getByRole('button', { name: 'Notifications (1)' })
  expect(bell.getAttribute('aria-expanded')).toBe('false')
  fireEvent.click(bell)

  expect(screen.getByRole('link', { name: 'You have a new task.' })).toBeTruthy()
  expect(screen.getByRole('link', { name: 'A Draft is waiting for your review.' })).toBeTruthy()
  // An already read notification has no mark-read action.
  expect(screen.getAllByRole('button', { name: 'Mark read' })).toHaveLength(1)

  fireEvent.click(screen.getByRole('button', { name: 'Mark read' }))
  expect(read).toEqual([notifications[0].id])

  fireEvent.click(screen.getByRole('link', { name: 'You have a new task.' }))
  expect(opened).toEqual([notifications[0]])
})

test('Notifications_bell_is_bilingual_and_empty_safe', () => {
  render(
    <LocaleProvider initialLocale="ar">
      <NotificationsBell items={[]} unreadCount={0} onOpen={() => {}} onMarkRead={() => {}} />
    </LocaleProvider>,
  )

  fireEvent.click(screen.getByRole('button', { name: 'الإشعارات (0)' }))
  expect(screen.getByText('لا توجد إشعارات.')).toBeTruthy()
})

test('Runtime_shell_mounts_the_bell_and_marks_read', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    if (url === '/bff/csrf')
      return new Response(JSON.stringify({ token: 'test-token' }),
        { status: 200, headers: { 'Content-Type': 'application/json' } })
    if (url.startsWith('/api/notifications/') && url.endsWith('/read'))
      return new Response(null, { status: 204 })
    if (url.startsWith('/api/notifications'))
      return new Response(JSON.stringify({ items: notifications }),
        { status: 200, headers: { 'Content-Type': 'application/json' } })
    if (url === '/api/runtime/context')
      return new Response(JSON.stringify({ applicationId: 'a', slug: 'hr', name: 'HR', partnerMode: 'internal' }),
        { status: 200, headers: { 'Content-Type': 'application/json' } })
    return new Response('{}', { status: 404 })
  }))

  render(
    <LocaleProvider initialLocale="en">
      <RuntimeApp formKey="main" />
    </LocaleProvider>,
  )

  const bell = await screen.findByRole('button', { name: 'Notifications (1)' })
  expect(calls.some((url) => url.startsWith('/api/notifications?take=50&lang=en'))).toBe(true)
  fireEvent.click(bell)
  fireEvent.click(screen.getByRole('button', { name: 'Mark read' }))
  await waitFor(() => expect(calls.some((url) =>
    url === `/api/notifications/${notifications[0].id}/read`)).toBe(true))
  await waitFor(() => expect(screen.queryByRole('button', { name: 'Mark read' })).toBeNull())
})
