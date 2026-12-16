import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../../i18n/LocaleProvider'
import PluginsPage, { type PluginRow } from './PluginsPage'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const applicationId = '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11'
const plugin: PluginRow = { id: 'egx.audit-note', version: '1.0.0', licence: 'MIT', enabled: false }

function renderPage(plugins: PluginRow[], onToggle = vi.fn(async () => {}), locale: 'en' | 'ar' = 'en') {
  render(
    <LocaleProvider initialLocale={locale}>
      <PluginsPage applicationId={applicationId} plugins={plugins} onToggle={onToggle} />
    </LocaleProvider>,
  )
  return onToggle
}

test('PluginsPage_renders_and_toggles', async () => {
  // Empty state.
  renderPage([])
  expect(screen.getByText('No plugins installed.')).toBeTruthy()
  cleanup()

  // Disabled plugin: the button asks to enable it with the flipped value.
  const onToggle = renderPage([plugin])
  expect(screen.getByText('egx.audit-note')).toBeTruthy()
  expect(screen.getByText('1.0.0')).toBeTruthy()
  expect(screen.getByText('MIT')).toBeTruthy()
  expect(screen.getByText('Disabled')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Enable egx.audit-note' }))
  await waitFor(() => expect(onToggle).toHaveBeenCalledWith('egx.audit-note', true))
  cleanup()

  // Enabled plugin: the button asks to disable it; Arabic labels are translated.
  const disable = vi.fn(async () => {})
  renderPage([{ ...plugin, enabled: true }], disable, 'ar')
  expect(screen.getByText('مفعّلة')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'تعطيل egx.audit-note' }))
  await waitFor(() => expect(disable).toHaveBeenCalledWith('egx.audit-note', false))
})
