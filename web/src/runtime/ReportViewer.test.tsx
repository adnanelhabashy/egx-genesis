import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import ReportViewer, { type ReportViewerProps } from './ReportViewer'

const ar: ReportViewerProps['lang'] = 'ar'

vi.mock('./TelerikViewer', () => ({
  default: ({ serviceUrl, lang }: { serviceUrl: string; lang: string }) => (
    <div data-testid="telerik-viewer" dir={lang === 'ar' ? 'rtl' : 'ltr'} data-service={serviceUrl} />
  ),
}))

const metadata = {
  key: 'orders-by-partner',
  title: 'Orders by Partner',
  parameters: [{ name: 'from', type: 'date', required: true }],
  viewer: { serviceUrl: '/api/runtime/reports/orders-by-partner/telerik', language: 'ar' },
}

beforeEach(() => {
  URL.createObjectURL = vi.fn(() => 'blob:report')
  URL.revokeObjectURL = vi.fn()
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return new Response(JSON.stringify({ token: 'csrf-token' }))
    if (url.startsWith('/api/runtime/reports/orders-by-partner?')) return new Response(JSON.stringify(metadata))
    if (url.endsWith('/run')) {
      const body = JSON.parse(String(init?.body)) as { format: string; parameters: Record<string, string> }
      if (!body.parameters.from)
        return new Response(JSON.stringify({ error: 'report_parameter_invalid', field: 'from' }), { status: 400 })
      if (body.format === 'viewer')
        return new Response(JSON.stringify({ runId: 'r1', serviceUrl: metadata.viewer.serviceUrl, language: 'ar' }))
      return new Response(new Blob(['%PDF-1.4']), { headers: { 'Content-Type': 'application/pdf' } })
    }
    return new Response('not found', { status: 404 })
  }))
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

test('ReportViewer_exports_pdf_in_arabic_rtl_with_csrf', async () => {
  const onError = vi.fn()
  render(
    <LocaleProvider initialLocale="ar">
      <ReportViewer reportKey="orders-by-partner" lang={ar} parameters={{ from: '2026-01-01' }} onError={onError} />
    </LocaleProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'تصدير PDF' }))
  await waitFor(() => expect(URL.createObjectURL).toHaveBeenCalled())
  const runCall = vi.mocked(fetch).mock.calls.find(([input]) => String(input).endsWith('/run'))
  expect(runCall?.[1]?.headers).toMatchObject({ 'X-CSRF-Token': 'csrf-token' })
  expect(JSON.parse(String(runCall?.[1]?.body))).toMatchObject({ format: 'pdf', lang: ar })
  expect(onError).not.toHaveBeenCalled()
})

test('ReportViewer_shows_missing_parameter_and_opens_viewer', async () => {
  const onError = vi.fn()
  render(
    <LocaleProvider initialLocale="ar">
      <ReportViewer reportKey="orders-by-partner" lang={ar} onError={onError} />
    </LocaleProvider>,
  )

  fireEvent.click(await screen.findByRole('button', { name: 'معاينة' }))
  await screen.findByText('قيمة المعامل from غير صالحة.')
  expect(onError).toHaveBeenCalledWith(400)

  fireEvent.change(screen.getByLabelText(/from/), { target: { value: '2026-01-01' } })
  fireEvent.click(screen.getByRole('button', { name: 'معاينة' }))
  const viewer = await screen.findByTestId('telerik-viewer')
  expect(viewer.getAttribute('dir')).toBe('rtl')
  expect(viewer.getAttribute('data-service')).toBe('/api/runtime/reports/orders-by-partner/telerik')
})
