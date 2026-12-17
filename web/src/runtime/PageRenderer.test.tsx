import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import type { PageDefinition } from './pageSchema'
import PageRenderer from './PageRenderer'
import defaultRenderers from './defaultRenderers'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const fixture: PageDefinition = {
  root: { component: 'page', props: { title: 'Examiners' } },
  components: {
    h1: { component: 'text', version: 1, props: { text: 'Examiners', headingLevel: 1 }, children: [] },
    open: { component: 'action', version: 1, props: { label: 'Open', url: '/disclosures' }, children: [] },
    list: {
      component: 'grid',
      version: 1,
      props: { entity: 'Disclosure', columns: [], label: 'All' },
      children: ['detail'],
    },
    detail: { component: 'text', version: 1, props: { text: 'Detail line' }, children: [] },
  },
  roles: ['Examiner'],
}

test('Renders_schema_fixture', async () => {
  const fetchMock = vi.fn(async () => new Response('[]', {
    status: 200,
    headers: { 'X-Total-Count': '0' },
  }))
  vi.stubGlobal('fetch', fetchMock)
  render(<PageRenderer schema={fixture} renderers={defaultRenderers} />)

  expect(screen.getByRole('main')).toBeTruthy()
  expect(screen.getByRole('heading', { level: 1, name: 'Examiners' })).toBeTruthy()
  expect(screen.getByRole('link', { name: 'Open' }).getAttribute('href')).toBe('/disclosures')
  expect(await screen.findByText('No rows to display.')).toBeTruthy()
  expect(fetchMock).toHaveBeenCalledWith('/api/records/Disclosure?take=50', expect.anything())
  expect(screen.getByText('Detail line')).toBeTruthy()
})

test('Unknown_component_placeholder', () => {
  const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
  const schema: PageDefinition = {
    root: { component: 'page', props: {} },
    components: {
      bad: {
        component: 'script',
        version: 1,
        props: { text: '<b>raw</b>', html: '<b>raw</b>', script: 'alert(1)', style: 'color:red', css: 'p{}' },
        children: [],
      },
    },
    roles: [],
  }

  render(<PageRenderer schema={schema} renderers={defaultRenderers} />)

  expect(screen.getByRole('note').textContent).toBe('Unknown component: script')
  expect(warn).toHaveBeenCalledWith('Unknown page component: script')
  expect(document.body.innerHTML).not.toContain('<b>raw</b>')
})
