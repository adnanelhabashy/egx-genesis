import { afterEach, describe, expect, test, vi } from 'vitest'
import { Formio } from '@formio/js/form'
import { fetchLookup, lookupState, registerLookupComponent } from './lookup'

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
    const state = await fetchLookup('status', 'en', '', new AbortController().signal)
    expect(state).toEqual({ state: 'error', message: 'forbidden' })
  })
})
