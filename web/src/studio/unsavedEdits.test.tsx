// #555: the Form, Theme, Data Model and JSON editors ask before unsaved edits are lost.
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { defaultTheme } from '../forms/themeTokens'
import { LocaleProvider } from '../i18n/LocaleProvider'
import StudioShell from './StudioShell'

afterEach(() => {
  cleanup()
  document.querySelectorAll('.egx-form-dialog').forEach((dialog) => dialog.remove())
  vi.unstubAllGlobals()
  history.replaceState(null, '', '/')
})

const contents: Record<string, unknown> = {
  'Form/main': { display: 'form', components: [{ type: 'textfield', key: 'title', label: 'Title', input: true }] },
  'Theme/theme': defaultTheme,
  'DataModel/Invoice': { storage: 'record_store', fields: [{ name: 'amount', type: 'number', required: false }] },
  'DataModel/Customer': { storage: 'managed', fields: [{ name: 'phone', type: 'string', required: false }] },
  'Rule/limit': { rules: [] },
}

function open(definition: string) {
  const base = '/api/design/applications/claims/definitions'
  vi.stubGlobal('fetch', vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return Response.json({ token: 't' })
    if (url === '/api/design/applications') return Response.json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] }] })
    if (url === base) return Response.json({ definitions: Object.keys(contents).map((name) => {
      const [kind, key] = name.split('/')
      return { kind, key, draftRevision: 1, activeVersion: null, differsFromActive: true }
    }) })
    if (options?.method === 'PUT') return Response.json({ revision: 2 })
    const content = contents[url.slice(base.length + 1)]
    return content === undefined ? Response.json({}, { status: 404 })
      : Response.json({ content: JSON.stringify(content), revision: 1, canEdit: true })
  }))
  history.replaceState(null, '', `/studio/claims/${definition.replace('Form/', 'form/')}`)
  return render(<LocaleProvider initialLocale="en"><StudioShell /></LocaleProvider>)
}

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

function browserAsks(): boolean {
  const event = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(event)
  return event.defaultPrevented
}

async function editForm(container: HTMLElement) {
  const box = container.querySelector('.formio-component-title')!.closest('.builder-component')!
  box.querySelector<HTMLElement>('[ref="removeComponent"]')!.click()
  await waitFor(() => expect(container.querySelector('.formio-component-title')).toBeNull())
}

const editors: [string, (container: HTMLElement) => Promise<unknown>, (container: HTMLElement) => void | Promise<void>][] = [
  ['Form/main', async (container) => {
    await waitFor(() => expect(container.querySelector('.formio-component-title')).toBeTruthy(), { timeout: 5000 })
    // The builder draws twice while it starts.
    await wait(500)
  }, editForm],
  ['Theme/theme', () => screen.findByLabelText('Name in English'),
    () => { fireEvent.change(screen.getByLabelText('Name in English'), { target: { value: 'New name' } }) }],
  ['DataModel/Invoice', () => screen.findByDisplayValue('amount'),
    () => { fireEvent.change(screen.getByDisplayValue('amount'), { target: { value: 'total' } }) }],
  ['Rule/limit', () => screen.findByDisplayValue('{"rules":[]}'),
    () => { fireEvent.change(screen.getByLabelText('Rule limit JSON'), { target: { value: '{"rules":[1]}' } }) }],
]

test.each(editors)('%s_asks_before_unsaved_edits_are_lost', async (definition, ready, edit) => {
  const { container } = open(definition)
  await ready(container)
  const here = location.pathname
  await wait(50)
  expect(browserAsks()).toBe(false)

  await edit(container)
  await waitFor(() => expect(browserAsks()).toBe(true))
  fireEvent.click(screen.getAllByRole('link', { name: 'Definitions' })[0])
  fireEvent.click(await screen.findByRole('button', { name: 'Stay' }))
  expect(location.pathname).toBe(here)

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(browserAsks()).toBe(false))
  fireEvent.click(screen.getAllByRole('link', { name: 'Definitions' })[0])
  await waitFor(() => expect(location.pathname).toBe('/studio/claims'))
  expect(screen.queryByText('Unsaved changes')).toBeNull()
}, 15_000)

test('Form_entity_is_an_edit_too', async () => {
  const { container } = open('Form/main')
  await editors[0][1](container)
  const entity = screen.getByPlaceholderText('Disclosure')
  fireEvent.change(entity, { target: { value: 'Claim' } })
  await waitFor(() => expect(browserAsks()).toBe(true))
  fireEvent.change(entity, { target: { value: '' } })
  await waitFor(() => expect(browserAsks()).toBe(false))
}, 15_000)

test('The_Data_Model_list_asks_before_it_replaces_edits', async () => {
  open('DataModel/Invoice')
  fireEvent.change(await screen.findByDisplayValue('amount'), { target: { value: 'total' } })
  const list = within(screen.getByRole('navigation', { name: 'Data Models' }))

  fireEvent.click(await list.findByRole('button', { name: 'Customer' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Stay' }))
  expect(screen.getByDisplayValue('total')).toBeTruthy()

  fireEvent.click(list.getByRole('button', { name: 'Customer' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Leave without saving' }))
  expect(await screen.findByDisplayValue('phone')).toBeTruthy()
  await waitFor(() => expect(browserAsks()).toBe(false))

  // Nothing edited: New opens at once. An edit there asks again.
  fireEvent.click(screen.getByRole('button', { name: /^New/ }))
  await waitFor(() => expect(screen.queryByDisplayValue('phone')).toBeNull())
  expect(screen.queryByText('Unsaved changes')).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Add field' }))
  await waitFor(() => expect(browserAsks()).toBe(true))
})

test('A_language_switch_keeps_a_Form_edit_unsaved', async () => {
  const { container } = open('Form/main')
  await editors[0][1](container)
  const switchTo = async (name: RegExp) => {
    fireEvent.keyDown(screen.getByRole('button', { name: /^(Language|اللغة):/ }), { key: 'Enter' })
    fireEvent.click(await screen.findByRole('menuitemradio', { name }))
    await wait(600)
  }
  await switchTo(/العربية/)
  expect(browserAsks()).toBe(false)
  await editForm(container)
  await switchTo(/English/)
  expect(browserAsks()).toBe(true)
}, 15_000)
