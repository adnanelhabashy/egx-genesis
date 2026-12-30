import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import PageNav from './PageNav'

afterEach(() => cleanup())

test('PageNav_lists_permitted_pages', () => {
  render(
    <LocaleProvider initialLocale="en">
      <PageNav items={[{ key: 'disclosures', title: { ar: 'الإفصاحات', en: 'Disclosures' }, order: 10 }]} />
    </LocaleProvider>,
  )

  expect(screen.getByRole('heading', { name: 'Pages' })).toBeTruthy()
  expect(screen.getByRole('link', { name: 'Disclosures' }).getAttribute('href')).toBe('/pages/disclosures')
})

test('PageNav_hides_when_empty', () => {
  const { container } = render(
    <LocaleProvider initialLocale="en">
      <PageNav items={[]} />
    </LocaleProvider>,
  )

  expect(container.firstChild).toBeNull()
})
