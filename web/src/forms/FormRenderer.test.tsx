import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import FormRenderer from './FormRenderer'
import type { FormSchema } from './schema'

afterEach(cleanup)

// #530: what the Form builder saves, with its own Submit button that turns itself off.
const schema = (): FormSchema => ({
  display: 'form',
  entity: 'Claim',
  components: [
    { type: 'textfield', key: 'title', label: 'Title', input: true, validate: { required: true } },
    {
      type: 'datagrid', key: 'items', label: 'Items', input: true,
      components: [{ type: 'textfield', key: 'name', label: 'Item name', input: true, validate: { required: true } }],
    },
    { type: 'button', key: 'submit', action: 'submit', label: 'Submit', input: true, disableOnInvalid: true },
  ],
} as FormSchema)

test('Submit_stays_on_and_shows_what_is_missing', async () => {
  const { container } = render(
    <LocaleProvider initialLocale="en"><FormRenderer schema={schema()} /></LocaleProvider>)
  const submit = await screen.findByRole('button', { name: 'Submit' }) as HTMLButtonElement
  await new Promise((resolve) => setTimeout(resolve, 300))
  const title = container.querySelector<HTMLInputElement>('input[name="data[title]"]')!
  fireEvent.input(title, { target: { value: 'x' } })
  fireEvent.input(title, { target: { value: '' } })
  await new Promise((resolve) => setTimeout(resolve, 300))
  expect(submit.disabled).toBe(false)

  // A grid starts without rows.
  fireEvent.click(screen.getByRole('button', { name: /add/i }))
  await waitFor(() => expect(container.querySelector('.formio-component-name input')).toBeTruthy())
  fireEvent.click(screen.getByRole('button', { name: 'Submit' }))
  await waitFor(() => {
    expect(container.querySelector('.formio-component-title .formio-errors')?.textContent).toMatch(/required/i)
    // A cell nobody has typed in says it too.
    expect(container.querySelector('.formio-component-name .formio-errors')?.textContent).toMatch(/required/i)
  })
})

test('The_reasons_are_Arabic_in_Arabic', async () => {
  const { container } = render(
    <LocaleProvider initialLocale="ar"><FormRenderer schema={schema()} /></LocaleProvider>)
  const submit = await screen.findByRole('button', { name: 'Submit' })
  await new Promise((resolve) => setTimeout(resolve, 300))
  fireEvent.click(submit)
  await waitFor(() => {
    expect(container.querySelector('.formio-component-title .formio-errors')?.textContent).toContain('الحقل «Title» مطلوب.')
    expect(container.textContent).toContain('يرجى تصحيح الأخطاء التالية قبل الإرسال.')
  })
  expect(container.textContent).not.toMatch(/is required|Please/)
})
