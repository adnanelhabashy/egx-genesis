import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import type { Locale } from '../i18n/strings'
import type { PageDefinition } from './pageSchema'
import PageRenderer from './PageRenderer'
import defaultRenderers from './defaultRenderers'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const fixture: PageDefinition = {
  root: { component: 'page', props: { title: 'Examiners' } },
  components: {
    h1: { component: 'text', version: 1, props: { text: 'Examiners', headingLevel: 1 }, children: [] },
    open: { component: 'action', version: 1, props: { label: 'Open', url: '/disclosures' }, children: [] },
    list: {
      component: 'grid',
      version: 1,
      props: { entity: 'Disclosure', columns: [], label: 'All' },
      children: ['detail'],
    },
    detail: { component: 'text', version: 1, props: { text: 'Detail line' }, children: [] },
  },
  roles: ['Examiner'],
}

test('Renders_schema_fixture', async () => {
  const fetchMock = vi.fn(async () => new Response('[]', {
    status: 200,
    headers: { 'X-Total-Count': '0' },
  }))
  vi.stubGlobal('fetch', fetchMock)
  render(<PageRenderer schema={fixture} renderers={defaultRenderers} />)

  expect(screen.getByRole('main')).toBeTruthy()
  expect(screen.getByRole('heading', { level: 1, name: 'Examiners' })).toBeTruthy()
  expect(screen.getByRole('link', { name: 'Open' }).getAttribute('href')).toBe('/disclosures')
  expect(await screen.findByText('No rows to display.')).toBeTruthy()
  expect(fetchMock).toHaveBeenCalledWith('/api/records/Disclosure?take=50', expect.anything())
  expect(screen.getByText('Detail line')).toBeTruthy()
})

test('Components_follow_the_stored_order_not_the_key_order', () => {
  const text = (value: string) => ({ component: 'text', version: 1, props: { text: value }, children: [] })
  render(<PageRenderer renderers={defaultRenderers} schema={{
    root: { component: 'page', props: {}, children: ['z', 'a'] },
    components: { a: text('second'), late: text('third'), z: text('first') },
    roles: [],
  }} />)
  expect(screen.getByRole('main').textContent).toBe('firstsecondthird')
})

test('Unknown_component_placeholder', () => {
  const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
  const schema: PageDefinition = {
    root: { component: 'page', props: {} },
    components: {
      bad: {
        component: 'script',
        version: 1,
        props: { text: '<b>raw</b>', html: '<b>raw</b>', script: 'alert(1)', style: 'color:red', css: 'p{}' },
        children: [],
      },
    },
    roles: [],
  }

  render(<PageRenderer schema={schema} renderers={defaultRenderers} />)

  expect(screen.getByRole('note').textContent).toBe('Unknown component: script')
  expect(warn).toHaveBeenCalledWith('Unknown page component: script')
  expect(document.body.innerHTML).not.toContain('<b>raw</b>')
})

// #504: a Grid on a Page, against a Records stand-in that refuses a blank filter like the server.
function renderGrid(props: Record<string, unknown>, locale: Locale = 'en') {
  const calls: URL[] = []
  vi.stubGlobal('fetch', vi.fn(async (path: string) => {
    const url = new URL(path, 'https://hr.example')
    calls.push(url)
    if (url.searchParams.getAll('filter').some((filter) => filter.startsWith(':')))
      return Response.json({ error: 'invalid_filter' }, { status: 400 })
    if (url.pathname.endsWith('/aggregate')) return Response.json({ groups: [{ group: 'fees', value: 7 }] })
    return Response.json([{ id: 'r1', dataModelVersion: 1, data: { reason: 'fees' } }], {
      headers: { 'X-Total-Count': '1' },
    })
  }))
  const schema: PageDefinition = {
    root: { component: 'page', props: {} },
    components: {
      list: {
        component: 'grid',
        version: 1,
        props: { entity: 'Disclosure', columns: [{ field: 'reason', header: 'Reason' }], ...props },
        children: [],
      },
    },
    roles: [],
  }
  render(
    <LocaleProvider initialLocale={locale}>
      <PageRenderer schema={schema} renderers={defaultRenderers} />
    </LocaleProvider>,
  )
  return calls
}

test.each<[Locale, string[]]>([
  ['ar', ['السبب', 'المبلغ', 'Old', 'Only English', 'blank']],
  ['en', ['Reason', 'Amount', 'Old', 'Only English', 'blank']],
])('Grid_headers_follow_the_reader_in_%s', async (locale, headers) => {
  renderGrid({ columns: [
    { field: 'reason', header: { ar: 'السبب', en: 'Reason' } },
    { field: 'amount', header: { ar: 'المبلغ', en: 'Amount' } },
    { field: 'old', header: 'Old' },
    { field: 'english', header: { ar: '', en: 'Only English' } },
    { field: 'blank', header: { ar: '', en: '' } },
    { field: 'none' },
  ] }, locale)

  const shown = (await screen.findAllByRole('columnheader')).map((cell) => cell.textContent)
  expect(shown.slice(0, headers.length)).toEqual(headers)
  // The last column holds the row actions; a column without a header is still not shown.
  expect(shown).toHaveLength(headers.length + 1)
})

test.each<[Locale, string]>([['ar', 'مرحبا'], ['en', 'Hello']])('Labels_follow_the_reader_in_%s', async (locale, shown) => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ value: 3, categories: [], series: [] })))
  const both = { ar: 'مرحبا', en: 'Hello' }
  const component = (name: string, props: Record<string, unknown>) => ({ component: name, version: 1, props, children: [] })
  render(
    <LocaleProvider initialLocale={locale}>
      <PageRenderer renderers={defaultRenderers} schema={{
        root: { component: 'page', props: {} },
        components: {
          heading: component('text', { text: both, headingLevel: 1 }),
          link: component('action', { label: both, url: '/claims' }),
          kpi: component('kpi', { label: both, entity: 'Claim', aggregate: 'count' }),
          chart: component('chart', { label: both, entity: 'Claim', groupBy: 'a', valueField: 'b', aggregate: 'sum', chartType: 'bar' }),
        },
        roles: [],
      }} />
    </LocaleProvider>,
  )

  expect(screen.getByRole('heading', { level: 1, name: shown })).toBeTruthy()
  expect(screen.getByRole('link', { name: shown })).toBeTruthy()
  expect(screen.getAllByRole('region', { name: shown })).toHaveLength(2)
  expect(await screen.findByText('3')).toBeTruthy()
})

const sentFilters = (calls: URL[], path: string) =>
  calls.filter((url) => url.pathname === path).map((url) => url.searchParams.getAll('filter'))

test.each([
  ['number', 1000, '1000'],
  ['negative number', -5, '-5'],
  ['fraction', 10.5, '10.5'],
  ['zero', 0, '0'],
  ['true', true, 'true'],
  ['false', false, 'false'],
  ['text', 'a:b', 'a:b'],
])('Grid_sends_a_%s_filter_to_rows_groups_and_export', async (_, value, sent) => {
  const calls = renderGrid({ filters: [{ field: 'amount', op: 'gte', value }] })
  expect(await screen.findByRole('table')).toBeTruthy()

  fireEvent.change(screen.getByLabelText('Group by'), { target: { value: 'reason' } })
  expect(await screen.findByText('fees: 7')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'CSV' }))
  await waitFor(() => expect(calls.at(-1)?.searchParams.get('format')).toBe('csv'))
  await waitFor(() =>
    expect(screen.getByRole('button', { name: 'XLSX' })).toHaveProperty('disabled', false))
  fireEvent.click(screen.getByRole('button', { name: 'XLSX' }))
  await waitFor(() => expect(calls.at(-1)?.searchParams.get('format')).toBe('xlsx'))

  const expected = [`amount:gte:${sent}`]
  expect(sentFilters(calls, '/api/records/Disclosure')).toEqual([expected])
  expect(sentFilters(calls, '/api/records/Disclosure/aggregate')).toEqual([expected])
  expect(sentFilters(calls, '/api/records/Disclosure/export')).toEqual([expected, expected])
})

const good = { field: 'reason', op: 'eq', value: 'fees' }

test.each<[string, unknown]>([
  ['a text entry', [good, 'reason:eq:fees']],
  ['a null entry', [good, null]],
  ['a list entry', [good, ['reason', 'eq', 'fees']]],
  ['no field', [good, { op: 'eq', value: 'fees' }]],
  ['a non-text field', [good, { field: 1, op: 'eq', value: 'fees' }]],
  ['no op', [good, { field: 'reason', value: 'fees' }]],
  ['a non-text op', [good, { field: 'reason', op: true, value: 'fees' }]],
  ['no value', [good, { field: 'reason', op: 'eq' }]],
  ['a null value', [good, { field: 'reason', op: 'eq', value: null }]],
  ['an object value', [good, { field: 'reason', op: 'eq', value: { a: 1 } }]],
  ['a list value', [good, { field: 'reason', op: 'eq', value: ['fees'] }]],
  ['a filter the server blanked', [good, { field: '', op: '', value: '' }]],
  ['filters as an object', good],
  ['filters as text', 'reason:eq:fees'],
  ['filters as null', null],
])('Grid_with_%s_shows_the_error_and_no_rows', async (_, filters) => {
  const calls = renderGrid({ filters })
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the grid.')
  expect(screen.queryByRole('table')).toBeNull()

  fireEvent.change(screen.getByLabelText('Group by'), { target: { value: 'reason' } })
  fireEvent.click(screen.getByRole('button', { name: 'CSV' }))
  await waitFor(() => expect(screen.getAllByRole('alert')).toHaveLength(2))
  expect(screen.queryByText('fees: 7')).toBeNull()

  const expected = Array.isArray(filters) ? ['reason:eq:fees', '::'] : ['::']
  expect(calls.map((url) => url.searchParams.getAll('filter'))).toEqual([expected, expected, expected])
})

test('Grid_shows_the_filter_error_in_Arabic', async () => {
  renderGrid({ filters: [{ field: 'reason', op: 'eq' }] }, 'ar')
  expect((await screen.findByRole('alert')).textContent).toBe('تعذّر تحميل الجدول.')
})

test.each<[string, Record<string, unknown>]>([
  ['no filters prop', {}],
  ['an empty list', { filters: [] }],
])('Grid_with_%s_shows_all_rows', async (_, props) => {
  const calls = renderGrid(props)
  expect(await screen.findByRole('table')).toBeTruthy()
  expect(sentFilters(calls, '/api/records/Disclosure')).toEqual([[]])
})
