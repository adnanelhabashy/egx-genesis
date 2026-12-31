import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import { EntryPointEditor } from './EntryPointEditor'

// Radix Select needs these browser APIs, which jsdom lacks.
Element.prototype.hasPointerCapture ??= () => false
Element.prototype.releasePointerCapture ??= () => {}
Element.prototype.scrollIntoView ??= () => {}

/** Opens the app's dropdown by its accessible name and picks an option by its label. */
function pickChoice(name: string, option: string) {
  fireEvent.keyDown(screen.getByRole('combobox', { name }), { key: 'Enter' })
  fireEvent.click(screen.getByRole('option', { name: option }))
}

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const appDefinitions = [
  { kind: 'Form', key: 'intake', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'Form', key: 'appeal', draftRevision: 1, activeVersion: null, differsFromActive: true },
  { kind: 'Workflow', key: 'approval', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'Workflow', key: 'escalation', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'DataModel', key: 'Claim', draftRevision: 1, activeVersion: 1, differsFromActive: false },
  { kind: 'DataModel', key: 'Appeal', draftRevision: 1, activeVersion: 1, differsFromActive: false },
]

function stubFetch(
  draftContent: string | null,
  onPut?: (body: Record<string, unknown>) => Response,
  canEdit = true,
) {
  const puts: Record<string, unknown>[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: appDefinitions })
    if (url === '/api/design/applications/claims/definitions/EntryPoint/submit-claim/active') return json({}, 404)
    if (url === '/api/design/applications/claims/definitions/EntryPoint/submit-claim') {
      if (options?.method === 'PUT') {
        const body = JSON.parse(String(options.body)) as Record<string, unknown>
        puts.push(body)
        return onPut ? onPut(body) : json({ revision: 3 })
      }
      if (draftContent === null) return json({}, 404)
      return json({ content: draftContent, revision: 2, canEdit })
    }
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  return puts
}

test('EntryPoint_loads_existing_draft_and_resaves_equivalent_json', async () => {
  const initial = {
    formKey: 'intake',
    workflowKey: 'approval',
    recordEntity: 'Claim',
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )

  expect(await screen.findByRole('combobox', { name: 'Form' })).toBeTruthy()
  expect(screen.getByRole('combobox', { name: 'Form' }).textContent).toContain('intake')
  expect(screen.getByRole('combobox', { name: 'Workflow' }).textContent).toContain('approval')
  expect(screen.getByRole('combobox', { name: 'Entity' }).textContent).toContain('Claim')
  expect(screen.getAllByText('On demand only (starts when a user submits the Form)').length).toBeGreaterThanOrEqual(1)

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  const saved = JSON.parse(String(puts[0].content)) as Record<string, unknown>
  expect(saved).toEqual(initial)
  expect('cron' in saved).toBe(false)
  expect(puts[0].expectedRevision).toBe(2)
})

test('EntryPoint_choice_change_produces_expected_json', async () => {
  const puts = stubFetch(
    JSON.stringify({
      formKey: 'intake',
      workflowKey: 'approval',
      recordEntity: 'Claim',
      cron: '0 8 * * 1',
    }),
  )

  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )

  const formCombo = await screen.findByRole('combobox', { name: 'Form' })
  fireEvent.click(formCombo)
  fireEvent.click(screen.getByRole('option', { name: 'appeal' }))

  fireEvent.click(screen.getByRole('combobox', { name: 'Workflow' }))
  fireEvent.click(screen.getByRole('option', { name: 'escalation' }))

  fireEvent.click(screen.getByRole('combobox', { name: 'Entity' }))
  fireEvent.click(screen.getByRole('option', { name: 'Appeal' }))

  // Switch schedule back to On demand -> cron must be omitted completely
  pickChoice('Schedule', 'On demand')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  const saved = JSON.parse(String(puts[0].content)) as Record<string, unknown>
  expect(saved).toEqual({
    formKey: 'appeal',
    workflowKey: 'escalation',
    recordEntity: 'Appeal',
  })
  expect('cron' in saved).toBe(false)
})

test('EntryPoint_preserves_unknown_keys_and_shows_warning_chips', async () => {
  const initial = {
    formKey: 'retired-form',
    workflowKey: 'retired-flow',
    recordEntity: 'LegacyEntity',
  }
  const puts = stubFetch(JSON.stringify(initial))

  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )

  expect(await screen.findByText('Missing in app: retired-form')).toBeTruthy()
  expect(screen.getByText('Missing in app: retired-flow')).toBeTruthy()
  expect(screen.getByText('Missing in app: LegacyEntity')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(puts).toHaveLength(1))

  expect(JSON.parse(String(puts[0].content))).toEqual(initial)
})

test('EntryPoint_cron_roundtrip_daily_weekly_monthly_and_advanced', async () => {
  // 1. Daily round-trip + edit time
  const dailyPuts = stubFetch(
    JSON.stringify({ formKey: 'intake', workflowKey: 'approval', recordEntity: 'Claim', cron: '30 14 * * *' }),
  )
  const { unmount: unmountDaily } = render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )
  await waitFor(() => expect(screen.getAllByText('Every day at 14:30 UTC').length).toBeGreaterThanOrEqual(1))
  expect(screen.getByRole('combobox', { name: 'Schedule' }).textContent).toContain('Every day')
  fireEvent.change(screen.getByLabelText('Time (UTC)'), { target: { value: '09:15' } })
  expect(screen.getAllByText('Every day at 09:15 UTC').length).toBeGreaterThanOrEqual(1)
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(dailyPuts).toHaveLength(1))
  expect((JSON.parse(String(dailyPuts[0].content)) as { cron: string }).cron).toBe('15 9 * * *')
  unmountDaily()

  // 2. Weekly round-trip + toggle days
  const weeklyPuts = stubFetch(
    JSON.stringify({ formKey: 'intake', workflowKey: 'approval', recordEntity: 'Claim', cron: '0 8 * * 1,3' }),
  )
  const { unmount: unmountWeekly } = render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )
  await waitFor(() => expect(screen.getAllByText('Every Monday, Wednesday at 08:00 UTC').length).toBeGreaterThanOrEqual(1))
  fireEvent.click(screen.getByRole('button', { name: 'Friday' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(weeklyPuts).toHaveLength(1))
  expect((JSON.parse(String(weeklyPuts[0].content)) as { cron: string }).cron).toBe('0 8 * * 1,3,5')
  unmountWeekly()

  // 3. Monthly round-trip + change day of month
  const monthlyPuts = stubFetch(
    JSON.stringify({ formKey: 'intake', workflowKey: 'approval', recordEntity: 'Claim', cron: '45 6 15 * *' }),
  )
  const { unmount: unmountMonthly } = render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )
  await waitFor(() => expect(screen.getAllByText('Every month on day 15 at 06:45 UTC').length).toBeGreaterThanOrEqual(1))
  pickChoice('Day of month', 'Day 28')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(monthlyPuts).toHaveLength(1))
  expect((JSON.parse(String(monthlyPuts[0].content)) as { cron: string }).cron).toBe('45 6 28 * *')
  unmountMonthly()

  // 4. Advanced / unparseable cron opens Advanced and preserves exact raw string
  const advancedPuts = stubFetch(
    JSON.stringify({ formKey: 'intake', workflowKey: 'approval', recordEntity: 'Claim', cron: '*/15 * * * *' }),
  )
  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )
  await waitFor(() => expect(screen.getAllByText('Custom schedule (UTC): */15 * * * *').length).toBeGreaterThanOrEqual(1))
  expect((screen.getByLabelText('Cron expression (5-field UTC)') as HTMLInputElement).value).toBe('*/15 * * * *')
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  await waitFor(() => expect(advancedPuts).toHaveLength(1))
  expect((JSON.parse(String(advancedPuts[0].content)) as { cron: string }).cron).toBe('*/15 * * * *')
})

test('EntryPoint_shows_draft_saved_once_after_a_save_and_not_on_open', async () => {
  stubFetch(JSON.stringify({ formKey: 'intake', workflowKey: 'approval', recordEntity: 'Claim' }))
  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )

  await screen.findByRole('combobox', { name: 'Form' })
  expect(screen.queryByText('Draft saved.')).toBeNull()
  expect(screen.getByText('Draft r2')).toBeTruthy()

  fireEvent.click(screen.getByRole('combobox', { name: 'Form' }))
  fireEvent.click(screen.getByRole('option', { name: 'appeal' }))
  expect(screen.getByText('Draft differs from active Version').dataset.slot).toBe('badge')

  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))
  expect(await screen.findByText('Draft r3')).toBeTruthy()
  expect(screen.getAllByText('Draft saved.')).toHaveLength(1)
  const message = screen.getByText('Draft saved.')
  expect(message.getAttribute('role')).toBe('status')
  expect(message.getAttribute('aria-live')).toBe('polite')
  expect(screen.getByRole('button', { name: 'Save Draft' }).closest('.sticky')?.contains(message)).toBe(true)
  expect(screen.queryByText('Draft differs from active Version')).toBeNull()

  // The next change replaces the message with the badge.
  const button = screen.getByRole('button', { name: 'Save Draft' }) as HTMLButtonElement
  await waitFor(() => expect(button.disabled).toBe(false))
  fireEvent.click(screen.getByRole('combobox', { name: 'Form' }))
  fireEvent.click(screen.getByRole('option', { name: 'intake' }))
  expect(screen.getByText('Draft differs from active Version')).toBeTruthy()
  expect(screen.queryByText('Draft saved.')).toBeNull()
})

test('EntryPoint_shows_the_badge_for_a_new_draft', async () => {
  stubFetch(null)
  render(
    <LocaleProvider initialLocale="en">
      <EntryPointEditor application="claims" definitionKey="submit-claim" />
    </LocaleProvider>,
  )

  await screen.findByRole('button', { name: 'Save Draft' })
  expect(screen.getByText('Not published yet').dataset.slot).toBe('badge')
  expect(screen.queryByText('Draft saved.')).toBeNull()
})
