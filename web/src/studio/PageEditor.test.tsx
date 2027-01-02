import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { defaultTheme } from '../forms/themeTokens'
import { builtInComponents, type PageDefinition } from '../runtime/pageSchema'
import { defaultPropsFor } from './pageAdapter'
import { PageEditor, PageDefinitionEditor } from './PageEditor'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

const samplePage: PageDefinition = {
  root: { component: 'page', props: {}, children: ['t1', 't2'] },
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
  expect(screen.getByTestId('canvas-t1').dataset.selected).toBe('true')
  expect(screen.getByTestId('canvas-t2').dataset.selected).toBeUndefined()
  fireEvent.click(screen.getByRole('button', { name: 'حفظ المسودة' }))
  return waitFor(() => expect(onSave).toHaveBeenCalled()).then(() => {
    const saved = onSave.mock.calls[0][0] as PageDefinition
    expect(saved.root.children).toEqual(['t2', 't1'])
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
  fireEvent.change(screen.getByLabelText('Text in English'), { target: { value: 'صافي الأرباح المعدل' } })
  fireEvent.click(save)
  await waitFor(() => expect(puts).toHaveLength(1))
  expect(puts[0].expectedRevision).toBe(3)
  expect(JSON.parse(puts[0].content).roles).toEqual(['examiner'])
  expect(JSON.parse(puts[0].content).components.t1.props.text).toEqual({ ar: 'صافي الأرباح', en: 'صافي الأرباح المعدل' })

  failNext = true
  fireEvent.click(save)
  await screen.findByText('This page changed (current revision 4).')
  expect((screen.getByLabelText('Text in English') as HTMLInputElement).value).toBe('صافي الأرباح المعدل')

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

test('Labels_and_grid_headers_are_edited_in_both_languages', async () => {
  const onSave = vi.fn(async (_page: PageDefinition, _expectedRevision: number) => ({ revision: 4 }))
  renderEditor({
    onSave,
    page: {
      ...samplePage,
      components: {
        ...samplePage.components,
        g1: {
          component: 'grid',
          version: 1,
          props: { entity: 'Claim', label: 'Claims', columns: [{ field: 'amount', header: 'Amount' }, { field: 'reason' }] },
          children: [],
        },
      },
    },
  }, 'en')
  fireEvent.click(screen.getByTestId('canvas-g1'))

  // An older single text fills both languages until one of them is changed.
  const arabic = screen.getByLabelText('Label in Arabic') as HTMLInputElement
  expect([arabic.value, arabic.dir, arabic.lang]).toEqual(['Claims', 'rtl', 'ar'])
  fireEvent.change(arabic, { target: { value: 'المطالبات' } })

  fireEvent.change(screen.getByLabelText('Header of amount in Arabic'), { target: { value: 'المبلغ' } })
  fireEvent.change(screen.getByLabelText('Header of reason in English'), { target: { value: 'Reason' } })
  const columns = [
    { field: 'amount', header: { ar: 'المبلغ', en: 'Amount' } },
    { field: 'reason', header: { ar: '', en: 'Reason' } },
  ]
  const json = screen.getByLabelText('Columns') as HTMLTextAreaElement
  expect(JSON.parse(json.value)).toEqual(columns)

  // Broken JSON cannot be overwritten by a header edit.
  const valid = json.value
  fireEvent.change(json, { target: { value: '[' } })
  expect((screen.getByLabelText('Header of amount in Arabic') as HTMLInputElement).disabled).toBe(true)
  fireEvent.change(json, { target: { value: valid } })

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(onSave).toHaveBeenCalled())
  expect(onSave.mock.calls[0][0].components.g1.props)
    .toEqual({ entity: 'Claim', label: { ar: 'المطالبات', en: 'Claims' }, columns })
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

const publishedPage: PageDefinition = { ...samplePage, roles: ['viewer'] }

// The design API as the Page editor uses it; `definitions` answers the role list.
function stubDesignApi({ page = samplePage, published = publishedPage, canEdit = true, noDraft = false, conflict = false,
  definitions = () => json({ definitions: ['examiner', 'viewer'].map((key) => ({ kind: 'RolePermissions', key }))
    .concat({ kind: 'Form', key: 'case' }) }) }: {
  page?: PageDefinition; published?: PageDefinition; canEdit?: boolean; noDraft?: boolean; conflict?: boolean; definitions?: () => Response
} = {}) {
  const saved: PageDefinition[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url.endsWith('/claims/definitions')) return definitions()
    if (url.endsWith('/Page/home/active')) return json({ content: JSON.stringify(published), version: 1 })
    if (url.endsWith('/Page/home') && options?.method === 'PUT') {
      if (conflict) return json({ error: 'stale_revision', currentRevision: 9 }, 409)
      saved.push(JSON.parse(JSON.parse(String(options.body)).content))
      return json({ revision: 3 + saved.length })
    }
    if (url.endsWith('/Page/home')) return noDraft ? json({ error: 'no_draft' }, 404)
      : json({ content: JSON.stringify(page), revision: 3, canEdit })
    throw new Error(`unexpected ${url}`)
  }))
  return saved
}

const openHome = (locale: 'ar' | 'en' = 'en') => render(
  <LocaleProvider initialLocale={locale}>
    <PageDefinitionEditor application="claims" definitionKey="home" />
  </LocaleProvider>,
)

const noRoleWarning = 'No role is chosen. After Publish, nobody can open this Page.'
const roleBox = (name: string | RegExp) =>
  within(screen.getByRole('group', { name: 'Who can open this Page' })).findByRole('checkbox', { name })
const isChecked = async (name: string | RegExp) => (await roleBox(name)).getAttribute('aria-checked') === 'true'
const saveDraft = () => fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

test('Roles_are_chosen_saved_reloaded_and_discarded', async () => {
  const saved = stubDesignApi()
  const first = openHome()
  await screen.findByRole('group', { name: 'Who can open this Page' })
  expect(await isChecked('viewer')).toBe(false)
  expect(await isChecked('examiner')).toBe(true)
  // Only roles are offered, not the Application's other Definitions.
  expect(screen.getAllByRole('checkbox')).toHaveLength(2)

  fireEvent.click(await roleBox('viewer'))
  fireEvent.click(await roleBox('examiner'))
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0]).toEqual({ ...samplePage, roles: ['viewer'] })
  first.unmount()

  const reloaded = stubDesignApi({ page: { ...samplePage, roles: ['examiner', 'viewer'] } })
  openHome()
  await screen.findByRole('group', { name: 'Who can open this Page' })
  expect(await isChecked('viewer')).toBe(true)
  expect(await isChecked('examiner')).toBe(true)

  fireEvent.click(await screen.findByRole('button', { name: 'Discard' }))
  fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }))
  await waitFor(() => expect(reloaded).toEqual([publishedPage]))
  await waitFor(async () => expect(await isChecked('examiner')).toBe(false))
  expect(await isChecked('viewer')).toBe(true)
})

test('New_page_preselects_no_role_warns_and_still_saves', async () => {
  const saved = stubDesignApi({ noDraft: true })
  openHome()
  await screen.findByRole('group', { name: 'Who can open this Page' })
  expect(await isChecked('viewer')).toBe(false)
  expect(await isChecked('examiner')).toBe(false)
  expect(screen.getByText(noRoleWarning)).toBeTruthy()

  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].roles).toEqual([])

  fireEvent.click(await roleBox('viewer'))
  expect(screen.queryByText(noRoleWarning)).toBeNull()
  fireEvent.click(await roleBox('viewer'))
  expect(screen.getByText(noRoleWarning)).toBeTruthy()
})

test('Unknown_stored_role_stays_until_cleared', async () => {
  const saved = stubDesignApi({ page: { ...samplePage, roles: ['ghost', 'viewer'] } })
  openHome()
  const ghost = /^ghost.*Unknown role: not in this Application$/
  await screen.findByRole('group', { name: 'Who can open this Page' })
  expect(await isChecked(ghost)).toBe(true)
  expect(await isChecked('viewer')).toBe(true)

  fireEvent.click(await roleBox('examiner'))
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].roles).toEqual(['ghost', 'viewer', 'examiner'])

  // Clearing it keeps the row, so a slip can be undone before Save.
  fireEvent.click(await roleBox(ghost))
  expect(await isChecked(ghost)).toBe(false)
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(2))
  expect(saved[1].roles).toEqual(['viewer', 'examiner'])
})

test.each([
  ['an HTTP error', () => json({ error: 'server' }, 500)],
  ['a body without definitions', () => json({})],
])('Failed_role_list_keeps_stored_roles after %s', async (_name, definitions) => {
  const saved = stubDesignApi({ definitions })
  openHome()
  expect(await screen.findByText('Could not load the roles of this Application. The roles already on this Page are kept.')).toBeTruthy()
  // Not marked unknown: without the list nobody knows that.
  expect(await isChecked('examiner')).toBe(true)
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].roles).toEqual(['examiner'])
})

test('Save_conflict_keeps_the_chosen_roles', async () => {
  stubDesignApi({ conflict: true })
  openHome()
  await screen.findByRole('group', { name: 'Who can open this Page' })
  fireEvent.click(await roleBox('viewer'))
  fireEvent.click(await roleBox('examiner'))
  saveDraft()
  await screen.findByText('This page changed (current revision 9).')
  expect(await isChecked('viewer')).toBe(true)
  expect(await isChecked('examiner')).toBe(false)
})

test('Reader_sees_the_roles_but_cannot_change_them', async () => {
  const saved = stubDesignApi({ canEdit: false })
  openHome()
  await screen.findByRole('group', { name: 'Who can open this Page' })
  const viewer = await roleBox('viewer') as HTMLButtonElement
  expect(viewer.disabled).toBe(true)
  fireEvent.click(viewer)
  expect(await isChecked('viewer')).toBe(false)
  expect(await isChecked('examiner')).toBe(true)
  expect(screen.queryByRole('button', { name: 'Save Draft' })).toBeNull()
  expect(saved).toEqual([])
})

test('Roles_are_arabic_in_arabic', async () => {
  stubDesignApi({ page: { ...samplePage, roles: [] } })
  openHome('ar')
  const group = await screen.findByRole('group', { name: 'من يمكنه فتح هذه الصفحة' })
  expect(await within(group).findByRole('checkbox', { name: 'viewer' })).toBeTruthy()
  expect(screen.getByText('لم يتم اختيار أي دور. بعد النشر لن يتمكن أحد من فتح هذه الصفحة.')).toBeTruthy()
})

test('Application_without_roles_says_so', async () => {
  stubDesignApi({ noDraft: true, definitions: () => json({ definitions: [] }) })
  openHome()
  expect(await screen.findByText('This Application has no roles yet. Create one under Roles and permissions.')).toBeTruthy()
})

test('New_grid_starts_with_page_size_50', async () => {
  const grid = builtInComponents.find((entry) => entry.component === 'grid')!
  expect(defaultPropsFor(grid).pageSize).toBe(50)

  const existing = { component: 'grid', version: 1, props: { entity: 'Claim', pageSize: 0 }, children: [] }
  const onSave = vi.fn(async (_page: PageDefinition, _expectedRevision: number) => ({ revision: 4 }))
  renderEditor({ onSave, page: { ...samplePage, components: { g1: existing } } }, 'en')
  saveDraft()
  await waitFor(() => expect(onSave).toHaveBeenCalled())
  expect(onSave.mock.calls[0][0].components.g1.props).toEqual(existing.props)
})

const withRootProps = (props: Record<string, unknown>): PageDefinition =>
  ({ ...samplePage, root: { ...samplePage.root, props } })
const titleInput = (name: string) => screen.getByLabelText(name, { exact: true }) as HTMLInputElement
const titles = () => [titleInput('Arabic title').value, titleInput('English title').value]
const typeTitle = (name: string, value: string) => fireEvent.change(titleInput(name), { target: { value } })

test('Title_is_typed_saved_reloaded_and_discarded', async () => {
  const saved = stubDesignApi({ page: withRootProps({ order: 7 }) })
  const first = openHome()
  await screen.findByLabelText('Arabic title')
  expect(titles()).toEqual(['', ''])
  expect([titleInput('Arabic title').dir, titleInput('Arabic title').lang]).toEqual(['rtl', 'ar'])
  expect([titleInput('English title').dir, titleInput('English title').lang]).toEqual(['ltr', 'en'])
  typeTitle('Arabic title', 'الطلبات')
  typeTitle('English title', 'Requests')
  // A change on the canvas goes through Puck and must not lose the title or `order`.
  fireEvent.click(screen.getByTestId('canvas-t1'))
  fireEvent.change(screen.getByLabelText('Text in English'), { target: { value: 'جديد' } })
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].root).toEqual({ ...samplePage.root, props: { order: 7, title: { ar: 'الطلبات', en: 'Requests' } } })
  expect(saved[0].components.t1.props.text).toEqual({ ar: 'صافي الأرباح', en: 'جديد' })
  first.unmount()

  const reloaded = stubDesignApi({ page: saved[0], published: withRootProps({ title: { ar: 'منشور', en: 'Published' } }) })
  openHome()
  await screen.findByLabelText('Arabic title')
  expect(titles()).toEqual(['الطلبات', 'Requests'])
  typeTitle('English title', 'Not saved')
  fireEvent.click(await screen.findByRole('button', { name: 'Discard' }))
  fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }))
  await waitFor(() => expect(titles()).toEqual(['منشور', 'Published']))
  expect(reloaded).toEqual([withRootProps({ title: { ar: 'منشور', en: 'Published' } })])
})

test('Old_text_title_shows_in_both_inputs_and_changes_shape_on_save', async () => {
  const saved = stubDesignApi({ page: withRootProps({ title: 'Requests', order: 2 }) })
  openHome()
  await screen.findByLabelText('Arabic title')
  expect(titles()).toEqual(['Requests', 'Requests'])
  expect(saved).toEqual([])
  typeTitle('Arabic title', 'الطلبات')
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].root.props).toEqual({ order: 2, title: { ar: 'الطلبات', en: 'Requests' } })
})

test.each([
  ['blank', { ar: ' ', en: '' }],
  ['wrongly typed', 5],
])('Title is optional: a %s one is not stored', async (_name, title) => {
  const saved = stubDesignApi({ page: withRootProps({ title }) })
  openHome()
  await screen.findByLabelText('Arabic title')
  expect(document.getElementById(titleInput('Arabic title').getAttribute('aria-describedby') ?? '')?.textContent)
    .toBe('Shown in links to this Page. If one is empty, the other is used; if both are empty, the Page key is shown.')
  saveDraft()
  await waitFor(() => expect(saved).toHaveLength(1))
  expect(saved[0].root.props).toEqual({})
})

test('Save_conflict_keeps_the_typed_title', async () => {
  stubDesignApi({ conflict: true })
  openHome()
  await screen.findByLabelText('Arabic title')
  typeTitle('Arabic title', 'الطلبات')
  typeTitle('English title', 'Requests')
  saveDraft()
  await screen.findByText('This page changed (current revision 9).')
  expect(titles()).toEqual(['الطلبات', 'Requests'])
})

test('Reader_sees_the_title_and_a_message_that_fits_a_page', async () => {
  stubDesignApi({ canEdit: false, page: withRootProps({ title: { ar: 'الطلبات', en: 'Requests' } }) })
  openHome()
  expect(await screen.findByText('Read-only: a Reviewer cannot save.')).toBeTruthy()
  expect(screen.queryByText('You may not save this Form.')).toBeNull()
  expect(titles()).toEqual(['الطلبات', 'Requests'])
  expect(titleInput('Arabic title').disabled).toBe(true)
  expect(titleInput('English title').disabled).toBe(true)
})

test('Title_labels_are_arabic_in_arabic', async () => {
  stubDesignApi()
  openHome('ar')
  expect(await screen.findByLabelText('العنوان بالعربية')).toBeTruthy()
  expect(screen.getByLabelText('العنوان بالإنجليزية')).toBeTruthy()
})

test('The_last_step_of_a_move_keeps_the_keyboard_focus', () => {
  const onSave = vi.fn(async (_page: PageDefinition, _expectedRevision: number) => ({ revision: 4 }))
  renderEditor({ onSave }, 'en')
  fireEvent.click(screen.getByTestId('canvas-t1'))
  const down = within(screen.getByTestId('page-properties')).getByRole('button', { name: 'Move down: Text' }) as HTMLButtonElement
  down.focus()
  fireEvent.click(down)
  // A disabled button would lose the focus in a browser; this one says it is off and does nothing.
  expect([down.disabled, down.getAttribute('aria-disabled'), document.activeElement === down]).toEqual([false, 'true', true])
  fireEvent.click(down)
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  return waitFor(() => expect(onSave.mock.calls[0]?.[0].root.children).toEqual(['t2', 't1']))
})

test('Unsaved_edits_are_reported_until_they_are_saved', async () => {
  const onDirtyChange = vi.fn()
  renderEditor({ onDirtyChange }, 'en')
  await new Promise((resolve) => setTimeout(resolve, 100))
  expect(onDirtyChange.mock.calls).toEqual([[false]])

  fireEvent.change(screen.getByLabelText('English title'), { target: { value: 'Results' } })
  await waitFor(() => expect(onDirtyChange).toHaveBeenLastCalledWith(true))
  const leaving = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(leaving)
  expect(leaving.defaultPrevented).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(onDirtyChange).toHaveBeenLastCalledWith(false))

  // A moved Component counts as well, and moving it back is no edit.
  fireEvent.click(screen.getByTestId('canvas-t1'))
  const move = (name: string) => fireEvent.click(within(screen.getByTestId('page-properties')).getByRole('button', { name }))
  move('Move down: Text')
  await waitFor(() => expect(onDirtyChange).toHaveBeenLastCalledWith(true))
  move('Move up: Text')
  await waitFor(() => expect(onDirtyChange).toHaveBeenLastCalledWith(false))
})
