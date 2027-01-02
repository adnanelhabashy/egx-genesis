import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import StartScreen from './StartScreen'
import { StartRefusedError } from './startError'

const attachment = vi.hoisted(() => ({ pending: false }))
let shownKeys: string[] = []
vi.mock('../forms/FormRenderer', () => ({
  default: ({ onReady, schema: shown }: {
    onReady?: (handle: { data: () => Record<string, unknown>; pendingAttachment: () => boolean }) => void
    schema: { components: { key: string }[] }
  }) => {
    shownKeys = shown.components.map((component) => component.key)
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
  components: [
    { type: 'day', key: 'incidentDate', label: 'Incident date' },
    { type: 'button', key: 'submit', action: 'submit', label: 'Submit' },
  ],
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
  // #542: the Form's own Submit button would save the record without starting the Workflow.
  expect(shownKeys).toEqual(['incidentDate'])
})

// #528: the server names some refusals with a code; the reader sees a sentence in their language.
test.each([
  ['en', 'Start', 'invalid_attachment', 'Incident date: This file cannot be used. Choose the file again.'],
  ['ar', 'ابدأ', 'attachment_not_bindable', 'Incident date: لا يمكن استخدام هذا الملف. اختر الملف مرة أخرى.'],
  ['ar', 'ابدأ', 'Required.', 'Incident date: هذا الحقل مطلوب.'],
] as const)('Start_shows_a_sentence_for_a_code in %s', async (locale, start, code, sentence) => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ content: JSON.stringify(schema) })))
  render(
    <LocaleProvider initialLocale={locale}>
      <StartScreen entryPoints={[entryPoint]}
        onStart={vi.fn().mockRejectedValue(new StartRefusedError(400, [{ field: 'incidentDate', message: code }]))} />
    </LocaleProvider>,
  )
  screen.getByRole('button', { name: 'disclosure' }).click()
  ;(await screen.findByRole('button', { name: start })).click()
  expect((await screen.findByText((text) => text.includes(sentence))).textContent).toBe(sentence)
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
