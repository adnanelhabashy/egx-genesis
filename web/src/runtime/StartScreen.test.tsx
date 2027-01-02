import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import StartScreen from './StartScreen'
import { StartRefusedError } from './startError'

const attachment = vi.hoisted(() => ({ pending: false }))
vi.mock('../forms/FormRenderer', () => ({
  default: ({ onReady }: { onReady?: (handle: { data: () => Record<string, unknown>; pendingAttachment: () => boolean }) => void }) => {
    onReady?.({ data: () => ({ incidentDate: '12/14/2026' }), pendingAttachment: () => attachment.pending })
    return <div data-testid="form-renderer" />
  },
}))

afterEach(() => {
  cleanup()
  attachment.pending = false
  vi.restoreAllMocks()
})

const schema = {
  display: 'form',
  entity: 'Disclosure',
  components: [{ type: 'day', key: 'incidentDate', label: 'Incident date' }],
}

const entryPoint = {
  key: 'disclosure',
  formKey: 'disclosure',
  workflowKey: 'disclosure',
  recordEntity: 'Disclosure',
}

// Checkpoint C3: a server invalid_data answer names its field; the Start screen shows the
// message against the Form's label instead of only "Could not start the Workflow."
test('Start_shows_the_server_field_error_and_sends_the_form_io_value', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ content: JSON.stringify(schema) }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  )))
  const onStart = vi.fn().mockRejectedValue(new StartRefusedError(400, [
    { field: 'incidentDate', message: 'Must be a date in YYYY-MM-DD format.' },
  ]))

  render(
    <LocaleProvider initialLocale="en">
      <StartScreen entryPoints={[entryPoint]} onStart={onStart} />
    </LocaleProvider>,
  )

  screen.getByRole('button', { name: 'disclosure' }).click()
  ;(await screen.findByRole('button', { name: 'Start' })).click()

  expect(await screen.findByText(/Incident date: Must be a date in YYYY-MM-DD format\./)).toBeTruthy()
  expect(onStart).toHaveBeenCalledWith('disclosure', { incidentDate: '12/14/2026' }, expect.any(String))
})

// The field of a file that is still being scanned or saved is empty, so a start would lose it.
test('Start_waits_for_an_attachment_that_is_not_ready', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ content: JSON.stringify(schema) }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  )))
  const onStart = vi.fn().mockResolvedValue({ startId: 's', recordId: 'r' })
  render(
    <LocaleProvider initialLocale="en">
      <StartScreen entryPoints={[entryPoint]} onStart={onStart} />
    </LocaleProvider>,
  )
  screen.getByRole('button', { name: 'disclosure' }).click()
  attachment.pending = true
  ;(await screen.findByRole('button', { name: 'Start' })).click()
  expect(await screen.findByText('Wait until the file is ready, then try again.')).toBeTruthy()
  expect(onStart).not.toHaveBeenCalled()

  attachment.pending = false
  screen.getByRole('button', { name: 'Start' }).click()
  await waitFor(() => expect(onStart).toHaveBeenCalledTimes(1))
})
