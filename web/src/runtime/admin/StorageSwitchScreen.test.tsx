import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { StorageSwitchScreen, type StorageSwitchScreenProps } from './StorageSwitchScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function props(overrides: Partial<StorageSwitchScreenProps> = {}): StorageSwitchScreenProps {
  return {
    applicationId: '11111111-1111-1111-1111-111111111111',
    entity: 'Disclosure',
    state: 'Requested',
    canApprove: true,
    canStart: false,
    onApprove: vi.fn(async () => {}),
    onStart: vi.fn(async () => {}),
    onCutOver: vi.fn(async () => {}),
    errors: [],
    ...overrides,
  }
}

test('StorageSwitchScreen', async () => {
  const requested = props()
  const { rerender } = render(
    <LocaleProvider initialLocale="en">
      <StorageSwitchScreen {...requested} />
    </LocaleProvider>,
  )
  expect(screen.getByText('Requested')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Approve switch' }))
  await waitFor(() => expect(requested.onApprove).toHaveBeenCalledTimes(1))
  expect(screen.queryByRole('button', { name: 'Start switch' })).toBeNull()

  const approved = props({ state: 'Approved', canStart: true })
  rerender(<LocaleProvider initialLocale="en"><StorageSwitchScreen {...approved} /></LocaleProvider>)
  expect(screen.queryByRole('button', { name: 'Approve switch' })).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: 'Start switch' }))
  await waitFor(() => expect(approved.onStart).toHaveBeenCalledTimes(1))

  const dualWrite = props({
    state: 'DualWrite',
    canStart: true,
    errors: ['switch_mismatch: cccccccc-cccc-cccc-cccc-cccccccccccc'],
  })
  rerender(<LocaleProvider initialLocale="en"><StorageSwitchScreen {...dualWrite} /></LocaleProvider>)
  expect(screen.getByRole('alert').textContent).toContain('switch_mismatch')
  fireEvent.click(screen.getByRole('button', { name: 'Cut over to Managed Table' }))
  await waitFor(() => expect(dualWrite.onCutOver).toHaveBeenCalledTimes(1))

  cleanup()
  render(<LocaleProvider initialLocale="ar"><StorageSwitchScreen {...props({ state: 'Done', canApprove: false })} /></LocaleProvider>)
  expect(screen.getByText('تم التحويل')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'اعتماد التحويل' })).toBeNull()
})
