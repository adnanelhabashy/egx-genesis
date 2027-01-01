import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import type { Locale } from '../i18n/strings'
import PageForm from './PageForm'
import PageRenderer from './PageRenderer'

let rendered: { schema?: { components?: { key: string }[] }; startId?: string } = {}
vi.mock('../forms/FormRenderer', async (original) => ({
  ...await original<typeof import('../forms/FormRenderer')>(),
  default: (props: typeof rendered & { onReady?: (handle: { data: () => Record<string, unknown> }) => void }) => {
    rendered = props
    props.onReady?.({ data: () => ({ amount: 7, submit: true }) })
    return <div data-testid="form-renderer" />
  },
}))

afterEach(() => {
  cleanup()
  rendered = {}
  vi.unstubAllGlobals()
  window.history.replaceState(null, '', '/')
})

const schema = {
  display: 'form',
  entity: 'Claim',
  components: [
    { type: 'number', key: 'amount', label: 'Amount' },
    { type: 'button', key: 'submit', action: 'submit', label: 'Submit' },
  ],
}
const claim = { key: 'claim', recordEntity: 'Claim' }

/** The server: the Form, and one answer for every write. Returns the writes it received. */
function serve(submission: unknown, answer: () => Response = () => Response.json({ startId: 's', recordId: 'r1' }, { status: 202 })) {
  const writes: { url: string; body: Record<string, unknown> }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, options?: RequestInit) => {
    if (url === '/bff/csrf') return Response.json({ token: 't' })
    if (options?.method === 'POST') {
      writes.push({ url, body: JSON.parse(String(options.body)) as Record<string, unknown> })
      return answer()
    }
    return Response.json({ content: JSON.stringify(schema), lookups: {}, submission })
  }))
  return writes
}

function show(locale: Locale = 'en') {
  const onOpenRecord = vi.fn()
  render(<LocaleProvider initialLocale={locale}><PageForm formKey="claim" onOpenRecord={onOpenRecord} /></LocaleProvider>)
  return onOpenRecord
}

test('Submitting_starts_the_Workflow_the_reader_may_start', async () => {
  const writes = serve({ entryPoints: [claim], startDenied: false })
  const onOpenRecord = show()

  fireEvent.click(await screen.findByRole('button', { name: 'Submit' }))

  const title = await screen.findByText('The Workflow started.')
  await waitFor(() => expect(document.activeElement?.contains(title)).toBe(true))
  // The Form's own Submit button saves the record by itself, so it is not rendered.
  expect(rendered.schema?.components?.map((component) => component.key)).toEqual(['amount'])
  expect(writes).toEqual([{
    url: '/api/runtime/entry-points/claim/start',
    body: { startId: rendered.startId, data: expect.objectContaining({ amount: 7 }) as unknown },
  }])

  fireEvent.click(screen.getByRole('button', { name: 'Open the record' }))
  expect(onOpenRecord).toHaveBeenCalledWith('Claim', 'r1')

  // The next Form is a new start, not a replay of this one.
  fireEvent.click(screen.getByRole('button', { name: 'Fill in the Form again' }))
  await screen.findByTestId('form-renderer')
  expect(rendered.startId).not.toBe(writes[0].body.startId)
})

test('A_Form_without_an_Entry_Point_saves_the_record', async () => {
  const writes = serve({ entryPoints: [], startDenied: false }, () => Response.json({ id: 'r2' }, { status: 201 }))
  const onOpenRecord = show()

  fireEvent.click(await screen.findByRole('button', { name: 'Submit' }))

  expect(await screen.findByText('Record r2 saved.')).toBeTruthy()
  expect(writes.map((write) => write.url)).toEqual(['/api/records/Claim'])
  fireEvent.click(screen.getByRole('button', { name: 'Open the record' }))
  expect(onOpenRecord).toHaveBeenCalledWith('Claim', 'r2')
})

test.each<[Locale, RegExp]>([['en', /your roles may not start/], ['ar', /لا تسمح أدوارك ببدئه/]])(
  'A_reader_who_may_not_start_it_is_refused_in_%s', async (locale, message) => {
    const writes = serve({ entryPoints: [], startDenied: true })
    show(locale)

    expect(await screen.findByText(message)).toBeTruthy()
    expect(screen.queryByTestId('form-renderer')).toBeNull()
    expect(screen.queryByRole('button')).toBeNull()
    expect(writes).toEqual([])
  })

test('A_start_permission_lost_meanwhile_is_refused_and_saves_nothing', async () => {
  const writes = serve({ entryPoints: [claim], startDenied: false }, () => Response.json({ error: 'forbidden' }, { status: 403 }))
  show()

  fireEvent.click(await screen.findByRole('button', { name: 'Submit' }))

  expect(await screen.findByText(/your roles may not start/)).toBeTruthy()
  expect(writes.map((write) => write.url)).toEqual(['/api/runtime/entry-points/claim/start'])
})

test('An_answer_that_does_not_say_how_to_submit_never_saves_a_record', async () => {
  serve(undefined)
  show()

  await screen.findByRole('status', { name: '' })
  await waitFor(() => expect(screen.getByRole('alert')).toBeTruthy())
  expect(screen.queryByRole('button')).toBeNull()
})

test('Several_Entry_Points_get_one_button_each', async () => {
  const writes = serve({ entryPoints: [claim, { key: 'urgent', recordEntity: 'Claim' }], startDenied: false })
  show()

  fireEvent.click(await screen.findByRole('button', { name: 'Submit to urgent' }))

  await screen.findByText('The Workflow started.')
  expect(screen.queryByRole('button', { name: 'Submit to claim' })).toBeNull()
  expect(writes.map((write) => write.url)).toEqual(['/api/runtime/entry-points/urgent/start'])
})

test('Server_field_errors_name_the_label_and_keep_the_Form', async () => {
  const writes = serve({ entryPoints: [claim], startDenied: false },
    () => Response.json({ error: 'invalid_data', errors: { amount: 'Must be positive.' } }, { status: 400 }))
  show()

  fireEvent.click(await screen.findByRole('button', { name: 'Submit' }))
  expect(await screen.findByText('Amount: Must be positive.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Submit' }))
  await waitFor(() => expect(writes).toHaveLength(2))
  // A retry is the same start, so it cannot create two.
  expect(writes[1].body.startId).toBe(writes[0].body.startId)
})

test('A_Page_shows_the_Form_and_the_readers_tasks', async () => {
  const task = {
    id: 't1', applicationId: 'app', name: 'Review the claim', revision: 1, state: 'Claimed', assignmentRule: 'role',
    assigneeId: null, assignmentRole: null, claimedBy: 'u', onBehalfOf: null, recordId: 'r1', entity: 'Claim', dueAt: null,
  }
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.startsWith('/api/tasks')
    ? Response.json([task])
    : Response.json({ content: JSON.stringify(schema), submission: { entryPoints: [], startDenied: false } })))
  const component = (name: string, props: Record<string, unknown>) => ({ component: name, version: 1, props, children: [] })
  render(
    <LocaleProvider initialLocale="en">
      <PageRenderer applicationId="app" schema={{
        root: { component: 'page', props: {} },
        components: { f: component('form', { form: 'claim' }), i: component('taskInbox', {}) },
        roles: [],
      }} />
    </LocaleProvider>,
  )

  expect(await screen.findByTestId('form-renderer')).toBeTruthy()
  expect(screen.getByRole('region', { name: /tasks/i })).toBeTruthy()
  fireEvent.click(await screen.findByRole('link', { name: 'Review the claim' }))
  expect(location.pathname + location.search).toBe('/tasks/t1?applicationId=app')
})

test('Submitting_refreshes_the_Grid_and_the_tasks_on_the_same_Page', async () => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  try {
    let submitted = false
    let taskReady = false
    vi.stubGlobal('fetch', vi.fn(async (url: string, options?: RequestInit) => {
      if (url === '/bff/csrf') return Response.json({ token: 't' })
      if (options?.method === 'POST') {
        submitted = true
        return Response.json({ startId: 's', recordId: 'r1' }, { status: 202 })
      }
      if (url.startsWith('/api/tasks')) return Response.json(taskReady ? [{
        id: 't1', applicationId: 'app', name: 'Review the claim', revision: 1, state: 'Claimed', assignmentRule: 'role',
        assigneeId: null, assignmentRole: null, claimedBy: 'u', onBehalfOf: null, recordId: 'r1', entity: 'Claim', dueAt: null,
      }] : [])
      if (url.startsWith('/api/records/')) return Response.json(submitted
        ? [{ id: 'r1', dataModelVersion: 1, data: { note: 'New claim' } }]
        : [{ id: 'r0', dataModelVersion: 1, data: { note: 'Old claim' } }])
      return Response.json({ content: JSON.stringify(schema), submission: { entryPoints: [claim], startDenied: false } })
    }))
    const component = (name: string, props: Record<string, unknown>) => ({ component: name, version: 1, props, children: [] })
    render(
      <LocaleProvider initialLocale="en">
        <PageRenderer applicationId="app" schema={{
          root: { component: 'page', props: {} },
          components: {
            f: component('form', { form: 'claim' }),
            g: component('grid', { entity: 'Claim', columns: [{ field: 'note', header: 'Note' }] }),
            i: component('taskInbox', {}),
          },
          roles: [],
        }} />
      </LocaleProvider>,
    )
    expect(await screen.findByText('Old claim')).toBeTruthy()

    fireEvent.click(await screen.findByRole('button', { name: 'Submit' }))
    expect(await screen.findByText('New claim')).toBeTruthy()
    expect(screen.queryByText('Review the claim')).toBeNull()

    // The worker creates the task after the start was accepted.
    taskReady = true
    await vi.advanceTimersByTimeAsync(2000)
    expect(await screen.findByText('Review the claim')).toBeTruthy()
  } finally {
    vi.useRealTimers()
  }
})
