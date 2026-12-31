import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatDate } from '../i18n/format'
import { LocaleProvider } from '../i18n/LocaleProvider'
import Grid, { type GridColumn, type GridRow } from './Grid'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const row: GridRow = {
  id: '11111111-1111-1111-1111-111111111111',
  dataModelVersion: 1,
  data: {
    amount: '1234.50',
    title: { ar: 'قرار', en: 'Decision' },
    day: '2026-03-15',
    when: '2026-03-15T10:30:00Z',
    urgent: true,
    reason: 'fees',
  },
}

const columns: GridColumn[] = [
  { field: 'amount', header: 'المبلغ' },
  { field: 'title', header: 'العنوان' },
  { field: 'day', header: 'التاريخ' },
  { field: 'when', header: 'الوقت' },
  { field: 'urgent', header: 'عاجل' },
  { field: 'reason', header: 'السبب' },
]

function jsonResponse(body: unknown, total = 1) {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'X-Total-Count': String(total) },
  })
}

test('Grid_component_states', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn((url: string) => {
    calls.push(String(url))
    return Promise.resolve(jsonResponse([row], 3))
  }))
  const onOpenRecord = vi.fn()
  const onStartWorkflow = vi.fn()

  render(
    <LocaleProvider initialLocale="ar">
      <Grid
        entity="Disclosure"
        columns={columns}
        sort={[{ field: 'amount', descending: true }]}
        filters={[{ field: 'reason', op: 'eq', value: 'fees' }]}
        pageSize={2}
        onOpenRecord={onOpenRecord}
        onStartWorkflow={onStartWorkflow}
      />
    </LocaleProvider>,
  )

  // Loading state, RTL direction and the initial page request.
  expect(screen.getByRole('status').textContent).toContain('جارٍ تحميل الجدول')
  expect(screen.getByRole('region', { name: 'Disclosure' }).getAttribute('dir')).toBe('rtl')
  expect(calls[0]).toContain('/api/records/Disclosure?')
  expect(calls[0]).toContain('take=2')
  expect(calls[0]).toContain('sort=amount%3Adesc')
  expect(calls[0]).toContain('filter=reason%3Aeq%3Afees')

  // Loaded table: Arabic headers, formatted cells and a keyboard-focusable sort control.
  expect(await screen.findByRole('table')).toBeTruthy()
  expect(screen.getByRole('columnheader', { name: 'المبلغ' }).getAttribute('aria-sort')).toBe('descending')
  const sortButton = screen.getByRole('button', { name: 'المبلغ' }) as HTMLButtonElement
  sortButton.focus()
  expect(document.activeElement).toBe(sortButton)
  expect(screen.getByText('1,234.50')).toBeTruthy()
  expect(screen.getByText('قرار')).toBeTruthy()
  expect(screen.queryByText('2026-03-15')).toBeNull()
  expect(screen.getByText(new Intl.DateTimeFormat('ar-EG-u-nu-latn-ca-gregory', {
    dateStyle: 'medium',
    timeZone: 'UTC',
  }).format(new Date('2026-03-15T00:00:00Z')))).toBeTruthy()
  expect(screen.getByText(formatDate('ar', '2026-03-15T10:30:00Z'))).toBeTruthy()
  expect(screen.getByText('نعم')).toBeTruthy()
  expect(screen.getByText('fees')).toBeTruthy()
  expect(screen.getByText('1–1 من 3')).toBeTruthy()

  // Row actions call back with the record id.
  fireEvent.click(screen.getByRole('button', { name: 'فتح السجل' }))
  expect(onOpenRecord).toHaveBeenCalledWith(row.id)
  fireEvent.click(screen.getByRole('button', { name: 'بدء سير العمل' }))
  expect(onStartWorkflow).toHaveBeenCalledWith(row.id)

  // Server-side sort: the active descending header toggles to ascending.
  fireEvent.click(sortButton)
  await waitFor(() => expect(calls.at(-1)).toContain('sort=amount&'))
  expect(screen.getByRole('columnheader', { name: 'المبلغ' }).getAttribute('aria-sort')).toBe('ascending')

  // Server-side paging: Next sends skip=2 and the definition pageSize.
  fireEvent.click(screen.getByRole('button', { name: 'التالي' }))
  await waitFor(() => expect(calls.at(-1)).toContain('skip=2'))
  expect(calls.at(-1)).toContain('take=2')
})

test('Grid_empty_and_error_states', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => jsonResponse([], 0)))
  const first = render(
    <LocaleProvider initialLocale="ar">
      <Grid entity="Disclosure" columns={columns} onOpenRecord={vi.fn()} onStartWorkflow={vi.fn()} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('لا توجد صفوف لعرضها.')).toBeTruthy()
  first.unmount()

  vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 500 })))
  render(
    <LocaleProvider initialLocale="ar">
      <Grid entity="Disclosure" columns={columns} onOpenRecord={vi.fn()} onStartWorkflow={vi.fn()} />
    </LocaleProvider>,
  )
  expect(await screen.findByRole('alert')).toBeTruthy()
  expect(screen.getByRole('alert').textContent).toContain('تعذّر تحميل الجدول.')
})

test('Grid_aggregate_function_and_numeric_value_field', async () => {
  const calls: string[] = []
  const numericRow: GridRow = {
    id: '22222222-2222-2222-2222-222222222222',
    dataModelVersion: 1,
    data: { amount: 100, tax: 5, reason: 'fees' },
  }
  const numericColumns: GridColumn[] = [
    { field: 'amount', header: 'Amount' },
    { field: 'tax', header: 'Tax' },
    { field: 'reason', header: 'Reason' },
  ]
  vi.stubGlobal('fetch', vi.fn((url: string) => {
    const target = String(url)
    calls.push(target)
    if (target.includes('/aggregate?'))
      return Promise.resolve(new Response(JSON.stringify({
        groups: [{ group: 'fees', value: 105 }],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } }))
    return Promise.resolve(jsonResponse([numericRow], 1))
  }))

  render(
    <LocaleProvider initialLocale="en">
      <Grid entity="Disclosure" columns={numericColumns} onOpenRecord={vi.fn()} onStartWorkflow={vi.fn()} />
    </LocaleProvider>,
  )
  expect(await screen.findByRole('table')).toBeTruthy()
  expect(screen.queryByLabelText('Value column')).toBeNull()

  fireEvent.change(screen.getByLabelText('Group by'), { target: { value: 'reason' } })
  fireEvent.change(screen.getByLabelText('Function'), { target: { value: 'sum' } })

  const valueSelect = screen.getByLabelText('Value column')
  expect(within(valueSelect).getByRole('option', { name: 'Amount' })).toBeTruthy()
  expect(within(valueSelect).getByRole('option', { name: 'Tax' })).toBeTruthy()
  expect(within(valueSelect).queryByRole('option', { name: 'Reason' })).toBeNull()

  fireEvent.change(valueSelect, { target: { value: 'tax' } })
  await waitFor(() => {
    const aggregate = calls.filter((call) => call.includes('/aggregate?')).at(-1)
    expect(aggregate).toContain('groupBy=reason')
    expect(aggregate).toContain('function=sum')
    expect(aggregate).toContain('valueField=tax')
  })
})

test('Grid_start_workflow_failure_is_shown', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => jsonResponse([row], 1)))
  const onStartWorkflow = vi.fn(async () => { throw new Error('no entry point') })
  render(
    <LocaleProvider initialLocale="ar">
      <Grid entity="Disclosure" columns={columns} onOpenRecord={vi.fn()} onStartWorkflow={onStartWorkflow} />
    </LocaleProvider>,
  )
  expect(await screen.findByRole('table')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'بدء سير العمل' }))
  expect(await screen.findByText('تعذّر بدء سير العمل.')).toBeTruthy()
})

test('Grid_search_reaches_rows_totals_and_export', async () => {
  const calls: URL[] = []
  vi.stubGlobal('fetch', vi.fn((url: string) => {
    const called = new URL(String(url), 'https://hr.egx.test')
    calls.push(called)
    if (called.pathname.endsWith('/aggregate'))
      return Promise.resolve(new Response(JSON.stringify({ groups: [{ group: 'fees', value: 1 }] })))
    if (called.searchParams.get('q') === 'nothing') return Promise.resolve(jsonResponse([], 0))
    return Promise.resolve(jsonResponse([row], 3))
  }))
  const last = (path: string) => calls.filter((url) => url.pathname === path).at(-1)?.searchParams
  const list = '/api/records/Disclosure'

  render(
    <LocaleProvider initialLocale="en">
      <Grid entity="Disclosure" columns={columns} pageSize={2} onOpenRecord={vi.fn()} onStartWorkflow={vi.fn()} />
    </LocaleProvider>,
  )
  await screen.findByRole('table')
  expect(last(list)?.has('q')).toBe(false)
  fireEvent.click(screen.getByRole('button', { name: 'Next' }))
  await waitFor(() => expect(last(list)?.get('skip')).toBe('2'))
  fireEvent.change(await screen.findByLabelText('Group by'), { target: { value: 'reason' } })

  // Typing alone sends nothing; submitting searches from the first page.
  const box = screen.getByRole('searchbox', { name: 'Search this grid' })
  fireEvent.change(box, { target: { value: ' أحمد ' } })
  expect(calls.some((url) => url.searchParams.has('q'))).toBe(false)
  fireEvent.submit(screen.getByRole('search'))
  await waitFor(() => expect(last(list)?.get('q')).toBe('أحمد'))
  expect(last(list)?.has('skip')).toBe(false)
  await waitFor(() => expect(last(`${list}/aggregate`)?.get('q')).toBe('أحمد'))
  fireEvent.click(screen.getByRole('button', { name: 'CSV' }))
  await waitFor(() => expect(last(`${list}/export`)?.get('q')).toBe('أحمد'))

  fireEvent.change(box, { target: { value: 'nothing' } })
  fireEvent.submit(screen.getByRole('search'))
  expect(await screen.findByText('No rows match the search.')).toBeTruthy()

  // Emptying the box shows every row again without a submit.
  fireEvent.change(box, { target: { value: '' } })
  await waitFor(() => expect(last(list)?.has('q')).toBe(false))
  expect(await screen.findByRole('table')).toBeTruthy()
})
