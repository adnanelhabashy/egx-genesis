import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { defaultTheme } from '../forms/themeTokens'
import { builtInComponents, type PageDefinition } from '../runtime/pageSchema'
import { PageEditor, PageDefinitionEditor } from './PageEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

const samplePage: PageDefinition = {
  root: { component: 'page', props: {} },
  components: {
    t1: { component: 'text', version: 1, props: { text: 'صافي الأرباح', headingLevel: 1 }, children: [] },
    t2: { component: 'text', version: 1, props: { text: 'تفاصيل الإفصاح', headingLevel: 2 }, children: [] },
  },
  roles: ['examiner'],
}

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), {
  status,
  headers: { 'Content-Type': 'application/json' },
})

function renderEditor(props: Partial<Parameters<typeof PageEditor>[0]> = {}, locale: 'ar' | 'en' = 'ar') {
  return render(
    <LocaleProvider initialLocale={locale}>
      <LanguageSwitch />
      <PageEditor
        page={samplePage}
        revision={3}
        components={builtInComponents}
        theme={defaultTheme}
        onSave={vi.fn(async () => ({ revision: 4 }))}
        onDiscard={vi.fn()}
        {...props}
      />
    </LocaleProvider>,
  )
}

test('Editor_mirrors_palette_and_drawer', async () => {
  renderEditor()
  const root = screen.getByTestId('page-editor')
  expect(root.getAttribute('dir')).toBe('rtl')
  expect(root.getAttribute('lang')).toBe('ar')
  expect(screen.getByTestId('page-drawer').getAttribute('data-side')).toBe('start')
  expect(await screen.findByRole('button', { name: 'Text' })).toBeTruthy()
  expect(await screen.findByRole('button', { name: 'Report Viewer' })).toBeTruthy()

  fireEvent.keyDown(screen.getByRole('button', { name: /اللغة/ }), { key: 'Enter' })
  fireEvent.click(await screen.findByRole('menuitemradio', { name: /English/ }))
  await waitFor(() => expect(root.getAttribute('dir')).toBe('ltr'))
  expect(root.getAttribute('lang')).toBe('en')
})

test('Raw_markup_absent', () => {
  renderEditor()
  const drawer = screen.getByTestId('page-drawer')
  expect(within(drawer).queryByText(/html|css|script|style/i)).toBeNull()

  fireEvent.click(screen.getByTestId('canvas-t1'))
  const panel = screen.getByTestId('page-properties')
  expect(panel.querySelector('[name="html"], [name="css"], [name="js"], [name="script"], [name="style"], [name="className"]')).toBeNull()
  expect(panel.querySelector('[contenteditable="true"]')).toBeNull()
  expect(within(panel).queryByLabelText(/html|css|script|style/i)).toBeNull()
})

test('Breakpoints', () => {
  renderEditor()
  const canvas = screen.getByTestId('preview-canvas')
  expect(canvas.style.inlineSize).toBe('1200px')
  fireEvent.click(screen.getByTestId('preview-tablet'))
  expect(canvas.style.inlineSize).toBe('768px')
  fireEvent.click(screen.getByTestId('preview-mobile'))
  expect(canvas.style.inlineSize).toBe('375px')
  fireEvent.click(screen.getByTestId('preview-desktop'))
  expect(canvas.style.inlineSize).toBe('1200px')
})

test('A11y_blocks_save', () => {
  const skipped: PageDefinition = {
    ...samplePage,
    components: {
      ...samplePage.components,
      t2: { component: 'text', version: 1, props: { text: 'تفاصيل الإفصاح', headingLevel: 3 }, children: [] },
    },
  }
  const { unmount } = renderEditor({ page: skipped })
  const save = screen.getByRole('button', { name: 'حفظ المسودة' }) as HTMLButtonElement
  expect(save.disabled).toBe(true)
  expect(screen.getByTestId('a11y-issues').textContent).toContain('t2')

  fireEvent.click(screen.getByTestId('canvas-t2'))
  fireEvent.change(screen.getByLabelText('مستوى العنوان'), { target: { value: '2' } })
  expect(screen.queryByTestId('a11y-issues')).toBeNull()
  expect(save.disabled).toBe(false)
  unmount()

  renderEditor({ theme: { ...defaultTheme, primary: '#14b8a6' } })
  expect((screen.getByRole('button', { name: 'حفظ المسودة' }) as HTMLButtonElement).disabled).toBe(true)
  expect(screen.getByTestId('a11y-issues').textContent).toContain('4.5')
})

test('Keyboard_move_up_and_down_reorders_components', () => {
  const onSave = vi.fn(async (_page: PageDefinition, _expectedRevision: number) => ({ revision: 4 }))
  renderEditor({ onSave })
  fireEvent.click(screen.getByTestId('canvas-t1'))
  fireEvent.click(within(screen.getByTestId('page-properties')).getByRole('button', { name: 'نقل لأسفل: Text' }))
  fireEvent.click(screen.getByRole('button', { name: 'حفظ المسودة' }))
  return waitFor(() => expect(onSave).toHaveBeenCalled()).then(() => {
    const saved = onSave.mock.calls[0][0] as PageDefinition
    expect(Object.keys(saved.components)).toEqual(['t2', 't1'])
  })
})

test('Save_revision_and_discard', async () => {
  const activePage: PageDefinition = {
    root: { component: 'page', props: {} },
    components: {
      t1: { component: 'text', version: 1, props: { text: 'الإصدار المنشور', headingLevel: 1 }, children: [] },
    },
    roles: ['examiner'],
  }
  const puts: { content: string; expectedRevision: number }[] = []
  let failNext = false
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url.endsWith('/Page/home/active')) return json({ content: JSON.stringify(activePage), version: 1 })
    if (url.endsWith('/Page/home') && options?.method === 'PUT') {
      if (failNext) {
        failNext = false
        return json({ error: 'stale_revision', currentRevision: 4 }, 409)
      }
      const body = JSON.parse(String(options.body))
      puts.push(body)
      return json({ revision: 5 })
    }
    if (url.endsWith('/Page/home')) return json({ content: JSON.stringify(samplePage), revision: 3, canEdit: true })
    return Promise.reject(new Error(`unexpected ${url}`))
  }))

  render(
    <LocaleProvider initialLocale="en">
      <PageDefinitionEditor application="claims" definitionKey="home" />
    </LocaleProvider>,
  )
  const save = await screen.findByRole('button', { name: 'Save Draft' }) as HTMLButtonElement
  await waitFor(() => expect(save.disabled).toBe(false))

  fireEvent.click(screen.getByTestId('canvas-t1'))
  fireEvent.change(screen.getByLabelText('Text', { exact: true }), { target: { value: 'صافي الأرباح المعدل' } })
  fireEvent.click(save)
  await waitFor(() => expect(puts).toHaveLength(1))
  expect(puts[0].expectedRevision).toBe(3)
  expect(JSON.parse(puts[0].content).roles).toEqual(['examiner'])
  expect(JSON.parse(puts[0].content).components.t1.props.text).toBe('صافي الأرباح المعدل')

  failNext = true
  fireEvent.click(save)
  await screen.findByText('This page changed (current revision 4).')
  expect((screen.getByLabelText('Text', { exact: true }) as HTMLInputElement).value).toBe('صافي الأرباح المعدل')

  fireEvent.click(screen.getByRole('button', { name: 'Discard' }))
  fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }))
  await waitFor(() => expect(puts).toHaveLength(2))
  expect(puts[1].expectedRevision).toBe(5)
  expect(JSON.parse(puts[1].content)).toEqual(activePage)
  expect(await screen.findByText('الإصدار المنشور')).toBeTruthy()
  expect((screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement).disabled).toBe(false)
})

test('Array_props_are_edited_as_json', async () => {
  const onSave = vi.fn(async (_page: PageDefinition, _expectedRevision: number) => ({ revision: 4 }))
  const columns = [{ field: 'amount', header: 'Amount' }]
  renderEditor({
    onSave,
    page: {
      ...samplePage,
      components: {
        ...samplePage.components,
        g1: { component: 'grid', version: 1, props: { entity: 'Claim', columns }, children: [] },
      },
    },
  }, 'en')
  const save = screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement
  fireEvent.click(screen.getByTestId('canvas-g1'))
  const field = screen.getByLabelText('Columns') as HTMLTextAreaElement
  expect(field.dir).toBe('ltr')
  expect(JSON.parse(field.value)).toEqual(columns)
  expect(screen.getByLabelText('Sort')).toBeTruthy()

  // Broken JSON and JSON the registry schema does not accept both block Save with a tied error.
  for (const bad of ['[{"field":', '{"field":"amount"}']) {
    fireEvent.change(field, { target: { value: bad } })
    expect(field.getAttribute('aria-invalid')).toBe('true')
    const error = document.getElementById(field.getAttribute('aria-describedby') ?? '')
    expect(error?.textContent).toContain('JSON list')
    expect(save.disabled).toBe(true)
  }

  // Leaving the field drops the invalid text: the Draft still holds the last valid value.
  fireEvent.click(screen.getByTestId('canvas-t1'))
  expect(save.disabled).toBe(false)
  fireEvent.click(screen.getByTestId('canvas-g1'))
  expect(JSON.parse((screen.getByLabelText('Columns') as HTMLTextAreaElement).value)).toEqual(columns)

  const filters = [{ field: 'status', op: 'eq', value: 'pending' }]
  fireEvent.change(screen.getByLabelText('Filters'), { target: { value: JSON.stringify(filters) } })
  expect(screen.getByLabelText('Filters').getAttribute('aria-invalid')).toBe('false')
  fireEvent.click(save)
  await waitFor(() => expect(onSave).toHaveBeenCalled())
  expect(onSave.mock.calls[0][0].components.g1.props).toEqual({ entity: 'Claim', columns, filters })
})

test('Array_prop_error_is_arabic_in_arabic', () => {
  renderEditor({
    page: { ...samplePage, components: { g1: { component: 'grid', version: 1, props: {}, children: [] } } },
  })
  fireEvent.click(screen.getByTestId('canvas-g1'))
  fireEvent.change(screen.getByLabelText('الأعمدة'), { target: { value: 'x' } })
  expect(screen.getByRole('alert').textContent).toContain('قائمة JSON')
})

test('Page_definition_editor_deletes_unpublished_draft', async () => {
  const onDeleted = vi.fn()
  const send = vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url.endsWith('/Page/home/active')) return json({ error: 'no_active_version' }, 404)
    if (url.endsWith('/Page/home') && options?.method === 'DELETE') return new Response(null, { status: 204 })
    if (url.endsWith('/Page/home')) return json({ content: JSON.stringify(samplePage), revision: 1, canEdit: true })
    return Promise.reject(new Error(`unexpected ${url}`))
  })
  vi.stubGlobal('fetch', send)

  render(
    <LocaleProvider initialLocale="en">
      <PageDefinitionEditor application="claims" definitionKey="home" onDeleted={onDeleted} />
    </LocaleProvider>,
  )

  const deleteButton = await screen.findByRole('button', { name: 'Delete draft' })
  expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull()
  fireEvent.click(deleteButton)
  fireEvent.click(screen.getByRole('button', { name: 'Delete' }))

  await waitFor(() => expect(send).toHaveBeenCalledWith(
    '/api/design/applications/claims/definitions/Page/home',
    expect.objectContaining({
      method: 'DELETE',
      headers: { 'X-CSRF-Token': 't' },
    }),
  ))
  await waitFor(() => expect(onDeleted).toHaveBeenCalledTimes(1))
})
