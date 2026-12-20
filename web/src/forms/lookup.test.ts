import { afterEach, describe, expect, test, vi } from 'vitest'
import { Formio } from '@formio/js/form'
import {
  createLookupSearch, fetchLookup, lookupState, lookupUrl, registerLookupComponent,
  type LookupItem, type LookupSearchState,
} from './lookup'

function jsonResponse(status: number, body: unknown): Response {
  return { status, ok: status >= 200 && status < 300, json: async () => body } as Response
}

interface MountedForm {
  host: HTMLDivElement
  form: { submission: { data: Record<string, unknown> }; destroy: () => void }
}

async function mount(component: Record<string, unknown>, lang: 'ar' | 'en' = 'ar'): Promise<MountedForm> {
  registerLookupComponent()
  const host = document.createElement('div')
  document.body.appendChild(host)
  const form = await Formio.createForm(host, { components: [component] }, { lang })
  return { host, form: form as unknown as MountedForm['form'] }
}

function selectComponent() {
  return { type: 'select', key: 'status', label: 'Status', input: true, dataSrc: 'values', lookup: 'status' }
}

function mockFetch(handler: (url: string) => Promise<Response> | Response) {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => handler(String(input)))
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

describe('Lookup component', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  test('Component_states shows loading, ready, empty and error in the UI language', async () => {
    expect(lookupState(200, { items: [{ value: 'open', label: 'مفتوح' }] }))
      .toEqual({ state: 'ready', items: [{ value: 'open', label: 'مفتوح' }] })
    expect(lookupState(200, { items: [] })).toEqual({ state: 'empty' })
    expect(lookupState(403, { error: 'forbidden' })).toEqual({ state: 'error', message: 'forbidden' })
    expect(lookupState(404, { error: 'lookup_not_found' }))
      .toEqual({ state: 'error', message: 'lookup_not_found' })
    expect(lookupState(503, { error: 'lookup_unavailable' }))
      .toEqual({ state: 'error', message: 'lookup_unavailable' })

    let resolveLoading!: (response: Response) => void
    const pending = new Promise<Response>((resolve) => { resolveLoading = resolve })
    const arFetch = mockFetch(() => pending)
    const arabic = await mount(selectComponent(), 'ar')
    await vi.waitFor(() =>
      expect(arabic.host.querySelector('[data-lookup-state="loading"]')).not.toBeNull())
    expect(arabic.host.querySelector('[data-lookup-root]')?.getAttribute('dir')).toBe('rtl')
    expect(arabic.host.textContent).toContain('جارٍ تحميل الخيارات…')
    expect(arFetch.mock.calls[0][0]).toBe('/api/lookups/status?q=&lang=ar')
    resolveLoading(jsonResponse(200, { items: [{ value: 'open', label: 'مفتوح' }] }))
    await vi.waitFor(() =>
      expect(arabic.host.querySelector('[data-lookup-state="ready"]')).not.toBeNull())
    const select = arabic.host.querySelector<HTMLSelectElement>('select')!
    expect(select.querySelector('option[value="open"]')?.textContent).toBe('مفتوح')
    select.value = 'open'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    await vi.waitFor(() => expect(arabic.form.submission.data.status).toBe('open'))
    arabic.form.destroy()

    mockFetch(() => jsonResponse(200, { items: [] }))
    const empty = await mount(selectComponent(), 'ar')
    await vi.waitFor(() =>
      expect(empty.host.querySelector('[data-lookup-state="empty"]')).not.toBeNull())
    expect(empty.host.textContent).toContain('لا توجد خيارات.')
    empty.form.destroy()

    mockFetch(() => jsonResponse(503, { error: 'lookup_unavailable' }))
    const failed = await mount(selectComponent(), 'en')
    await vi.waitFor(() =>
      expect(failed.host.querySelector('[data-lookup-state="error"]')).not.toBeNull())
    expect(failed.host.querySelector('[data-lookup-root]')?.getAttribute('dir')).toBe('ltr')
    expect(failed.host.textContent).toContain('Could not load the options.')
    expect(failed.host.querySelector('option')).toBeNull()
    failed.form.destroy()

    mockFetch(() => jsonResponse(200, { items: [{ value: 'open', label: 'Open' }] }))
    const english = await mount(selectComponent(), 'en')
    await vi.waitFor(() =>
      expect(english.host.querySelector('[data-lookup-state="ready"]')).not.toBeNull())
    expect(english.host.querySelector('option[value="open"]')?.textContent).toBe('Open')
    english.form.destroy()
  })

  test('Radio_submits_key_only', async () => {
    mockFetch(() => jsonResponse(200, { items: [{ value: 'open', label: 'Open' }] }))
    const radio = await mount({
      type: 'radio', key: 'status', label: 'Status', input: true, values: [], lookup: 'status',
    }, 'en')
    const option = await vi.waitFor(() => {
      const found = radio.host.querySelector<HTMLInputElement>('input[type="radio"][value="open"]')
      expect(found).not.toBeNull()
      return found!
    })
    option.checked = true
    option.dispatchEvent(new Event('change', { bubbles: true }))
    await vi.waitFor(() => expect(radio.form.submission.data.status).toBe('open'))
    expect(typeof radio.form.submission.data.status).toBe('string')
    radio.form.destroy()
  })

  test('Non_lookup_select_is_not_taken_over', async () => {
    registerLookupComponent()
    const host = document.createElement('div')
    document.body.appendChild(host)
    const form = await Formio.createForm(host, {
      components: [{
        type: 'select', key: 'plain', label: 'Plain', input: true, dataSrc: 'values',
        data: { values: [{ label: 'Alpha', value: 'alpha' }] },
      }],
    }, { lang: 'en' })
    await vi.waitFor(() => expect(host.textContent).toContain('Alpha'))
    expect(host.querySelector('[data-lookup-root]')).toBeNull()
    ;(form as unknown as { destroy: () => void }).destroy()
  })

  test('fetchLookup_maps_http_errors_to_error_state', async () => {
    mockFetch(() => jsonResponse(403, { error: 'forbidden' }))
    const state = await fetchLookup('status', 'en', '', [], {}, new AbortController().signal)
    expect(state).toEqual({ state: 'error', message: 'forbidden' })
  })

  test('Debounce_and_out_of_order', async () => {
    vi.useFakeTimers()
    try {
      const pending: { q: string; signal: AbortSignal; resolve: (items: LookupItem[]) => void }[] = []
      const fetchPage = vi.fn((q: string, signal: AbortSignal) => new Promise<LookupItem[]>((resolve) => {
        pending.push({ q, signal, resolve })
      }))
      const states: LookupSearchState[] = []
      const search = createLookupSearch(fetchPage, {
        minLength: 2, pageSize: 20, lang: 'en',
        onChange: (state) => states.push(state),
      })

      search.search('a')
      expect(search.state).toBe('tooShort')
      expect(fetchPage).not.toHaveBeenCalled()

      search.search('ce')
      search.search('cem')
      search.search('ceme')
      vi.advanceTimersByTime(299)
      expect(fetchPage).not.toHaveBeenCalled()
      vi.advanceTimersByTime(1)
      expect(fetchPage).toHaveBeenCalledTimes(1)
      expect(pending[0].q).toBe('ceme')
      expect(search.state).toBe('loading')

      search.select({ value: 'cement-co', label: 'Cement Co' })
      search.search('bank')
      expect(pending[0].signal.aborted).toBe(true)
      vi.advanceTimersByTime(300)
      expect(fetchPage).toHaveBeenCalledTimes(2)

      pending[1].resolve([{ value: 'bank-co', label: 'Bank Co' }])
      await Promise.resolve()
      await Promise.resolve()
      expect(search.state).toBe('ready')
      expect(search.items).toEqual([{ value: 'bank-co', label: 'Bank Co' }])
      expect(search.selected).toEqual({ value: 'cement-co', label: 'Cement Co' })

      // A late response from the aborted request never overwrites the newer page or selection.
      pending[0].resolve([{ value: 'stale-co', label: 'Stale Co' }])
      await Promise.resolve()
      await Promise.resolve()
      expect(search.state).toBe('ready')
      expect(search.items).toEqual([{ value: 'bank-co', label: 'Bank Co' }])
      expect(search.selected).toEqual({ value: 'cement-co', label: 'Cement Co' })
      expect(states).toContain('tooShort')
    } finally {
      vi.useRealTimers()
    }
  })

  test('Cascade_clears', async () => {
    expect(lookupUrl('company', [{ name: 'sector', from: 'field', source: 'sector', type: 'string' }],
      { sector: 'banking' }, 'ce', 'en'))
      .toBe('/api/lookups/company?sector=banking&q=ce&lang=en')
    expect(lookupUrl('company', [
      { name: 'sector', from: 'field', source: 'sector', type: 'string' },
      { name: 'kind', from: 'constant', source: 'listed', type: 'string' },
    ], { sector: 'banking & co' }, '', 'en'))
      .toBe('/api/lookups/company?sector=banking%20%26%20co&kind=listed&q=&lang=en')

    // Promise.withResolvers is not in this project's TypeScript lib target.
    let releaseBanking: (response: Response) => void = () => {}
    const bankingPending = new Promise<Response>((resolve) => { releaseBanking = resolve })
    const fetchMock = mockFetch((url) => {
      const parsed = new URL(url, 'https://egx.test')
      if (parsed.pathname === '/api/lookups/map-category') {
        switch (parsed.searchParams.get('sector')) {
          case 'banking': return bankingPending
          case 'cement': return jsonResponse(200, { items: [{ value: 'cement-co', label: 'Cement Co' }] })
          case 'finance': return jsonResponse(200, { items: [{ value: 'finance-co', label: 'Finance Co' }] })
          default: return jsonResponse(200, { items: [] })
        }
      }
      if (parsed.pathname === '/api/lookups/map-company') {
        switch (parsed.searchParams.get('category')) {
          case 'cement-co': return jsonResponse(200, { items: [{ value: 'cement-child', label: 'Cement Child' }] })
          case 'bank-co': return jsonResponse(200, { items: [{ value: 'bank-child', label: 'Bank Child' }] })
          default: return jsonResponse(200, { items: [] })
        }
      }
      return jsonResponse(200, { items: [] })
    })

    registerLookupComponent()
    const host = document.createElement('div')
    document.body.appendChild(host)
    const form = await Formio.createForm(host, {
      display: 'form',
      components: [
        {
          type: 'select', key: 'sector', label: 'Sector', input: true, dataSrc: 'values',
          data: { values: [{ value: 'banking', label: 'Banking' }, { value: 'cement', label: 'Cement' },
            { value: 'finance', label: 'Finance' }] },
        },
        { type: 'select', key: 'category', label: 'Category', input: true, dataSrc: 'values', lookup: 'map-category' },
        { type: 'select', key: 'company', label: 'Company', input: true, dataSrc: 'values', lookup: 'map-company' },
      ],
    }, {
      lang: 'en',
      lookups: {
        'map-category': [{ name: 'sector', from: 'field', source: 'sector', type: 'string' }],
        'map-company': [{ name: 'category', from: 'field', source: 'category', type: 'string' }],
      },
    })
    const mounted = form as unknown as MountedForm['form'] & {
      getComponent: (key: string) => { setValue: (value: unknown, flags?: Record<string, unknown>) => void }
    }
    const setSector = (value: string) => mounted.getComponent('sector').setValue(value, { modified: true })

    await vi.waitFor(() => expect(fetchMock.mock.calls.length).toBeGreaterThanOrEqual(2))
    setSector('banking')
    await vi.waitFor(() => expect(fetchMock.mock.calls.some(([url]) =>
      String(url) === '/api/lookups/map-category?sector=banking&q=&lang=en')).toBe(true))

    // A newer parent value wins; the older response is never shown even when it resolves last.
    setSector('cement')
    const lookupRoots = () => host.querySelectorAll<HTMLElement>('[data-lookup-root]')
    const categoryRoot = lookupRoots()[0]
    await vi.waitFor(() => {
      const option = categoryRoot.querySelector('option[value="cement-co"]')
      expect(option).not.toBeNull()
    })
    releaseBanking(jsonResponse(200, { items: [{ value: 'stale-co', label: 'Stale Co' }] }))
    for (let tick = 0; tick < 5; tick++) await Promise.resolve()
    expect(categoryRoot.querySelector('option[value="stale-co"]')).toBeNull()
    expect(Array.from(categoryRoot.querySelectorAll('option')).map((option) => option.value))
      .toEqual(['', 'cement-co'])

    // Selecting the child advances the chain A -> B -> C.
    const category = host.querySelector<HTMLSelectElement>('select#category')!
    category.value = 'cement-co'
    category.dispatchEvent(new Event('change', { bubbles: true }))
    const companyRoot = lookupRoots()[1]
    await vi.waitFor(() => expect(companyRoot.querySelector('option[value="cement-child"]')).not.toBeNull())
    const company = host.querySelector<HTMLSelectElement>('select#company')!
    company.value = 'cement-child'
    company.dispatchEvent(new Event('change', { bubbles: true }))
    await vi.waitFor(() => {
      expect(mounted.submission.data.category).toBe('cement-co')
      expect(mounted.submission.data.company).toBe('cement-child')
    })

    // Changing A invalidates B, and clearing B reloads and clears C.
    setSector('finance')
    await vi.waitFor(() => {
      expect(mounted.submission.data.category ?? '').toBe('')
      expect(mounted.submission.data.company ?? '').toBe('')
    })
    const urls = fetchMock.mock.calls.map(([url]) => String(url))
    expect(urls).toContain('/api/lookups/map-category?sector=banking&q=&lang=en')
    expect(urls).toContain('/api/lookups/map-category?sector=cement&q=&lang=en')
    expect(urls).toContain('/api/lookups/map-category?sector=finance&q=&lang=en')
    expect(urls).toContain('/api/lookups/map-company?category=cement-co&q=&lang=en')
    expect(urls).toContain('/api/lookups/map-company?category=&q=&lang=en')
    expect(Array.from(categoryRoot.querySelectorAll('option')).map((option) => option.value))
      .toEqual(['', 'finance-co'])
    expect(companyRoot.querySelector('option')).toBeNull()
    expect(companyRoot.getAttribute('data-lookup-state')).toBe('empty')
    mounted.destroy()
  })
})
