import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import JsonDefinitionEditor from './JsonDefinitionEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  document.documentElement.dir = ''
  document.documentElement.lang = ''
})

function respond(status: number, body: unknown): Response {
  return { ok: status >= 200 && status < 300, status, json: async () => body } as Response
}

test('Json_editor_shows_delete_when_no_active_version_and_confirms_delete', async () => {
  const onDeleted = vi.fn()
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    if (options?.method === 'DELETE') return { ok: true, status: 204, json: async () => undefined } as Response
    return respond(200, { content: '{"when":true}', revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)

  render(<JsonDefinitionEditor application="claims" kind="Rule" definitionKey="intake" onDeleted={onDeleted} />)

  const deleteButton = await screen.findByRole('button', { name: 'Delete draft' }) as HTMLButtonElement
  expect(deleteButton.disabled).toBe(false)
  expect(deleteButton.getAttribute('data-variant')).toBe('destructive')
  expect(deleteButton.querySelector('svg')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull()

  fireEvent.click(deleteButton)
  expect(screen.getByRole('dialog')).toBeTruthy()
  expect(screen.getByText('Delete draft?')).toBeTruthy()
  expect(screen.getByText(/This removes the Draft; nothing was published\./)).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(send).toHaveBeenCalledWith(
    '/api/design/applications/claims/definitions/Rule/intake',
    expect.objectContaining({
      method: 'DELETE',
      headers: { 'X-CSRF-Token': 't' },
    }),
  ))
  await waitFor(() => expect(onDeleted).toHaveBeenCalledTimes(1))
})

test('Json_editor_cancel_and_escape_do_nothing_and_return_focus', async () => {
  const send = vi.fn(async (url: string) => {
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    return respond(200, { content: '{"when":true}', revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)

  render(<JsonDefinitionEditor application="claims" kind="Rule" definitionKey="intake" />)

  const deleteButton = await screen.findByRole('button', { name: 'Delete draft' })
  fireEvent.click(deleteButton)
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(deleteButton)

  fireEvent.click(deleteButton)
  fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' })
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(deleteButton)
  expect(send.mock.calls.some((call) => ((call as unknown[])[1] as RequestInit | undefined)?.method === 'DELETE')).toBe(false)
})

test('Json_editor_delete_404_and_other_errors_show_alert_and_keep_editor', async () => {
  let deleteStatus = 404
  const send = vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return respond(200, { token: 't' })
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    if (options?.method === 'DELETE') {
      return deleteStatus === 404
        ? respond(404, { error: 'no_draft' })
        : respond(500, { error: 'server_error' })
    }
    return respond(200, { content: '{"when":"keep"}', revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)

  render(<JsonDefinitionEditor application="claims" kind="Rule" definitionKey="intake" />)

  fireEvent.click(await screen.findByRole('button', { name: 'Delete draft' }))
  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('No Draft exists to delete.'))
  expect((screen.getByLabelText('Rule intake JSON') as HTMLTextAreaElement).value).toBe('{"when":"keep"}')

  deleteStatus = 500
  fireEvent.click(screen.getByRole('button', { name: 'Delete draft' }))
  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('Could not delete the Draft (500)'))
  expect((screen.getByLabelText('Rule intake JSON') as HTMLTextAreaElement).value).toBe('{"when":"keep"}')
})

test('Json_editor_delete_dialog_renders_arabic_rtl', async () => {
  const send = vi.fn(async (url: string) => {
    if (url.endsWith('/active')) return respond(404, { error: 'no_active_version' })
    return respond(200, { content: '{"when":true}', revision: 1, canEdit: true })
  })
  vi.stubGlobal('fetch', send)

  render(
    <LocaleProvider initialLocale="ar">
      <JsonDefinitionEditor application="claims" kind="Rule" definitionKey="intake" />
    </LocaleProvider>,
  )

  const deleteButton = await screen.findByRole('button', { name: 'حذف المسودة' })
  expect(deleteButton.getAttribute('data-variant')).toBe('destructive')
  expect(deleteButton.getAttribute('data-size')).toBe('default')

  fireEvent.click(deleteButton)
  const dialog = screen.getByRole('dialog')
  expect(dialog.getAttribute('dir')).toBe('rtl')
  expect(dialog.getAttribute('lang')).toBe('ar')
  expect(screen.getByText('حذف المسودة؟')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'إلغاء' })).toBeTruthy()
  expect(screen.getByRole('button', { name: 'حذف' })).toBeTruthy()
})
