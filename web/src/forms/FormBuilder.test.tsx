import { cleanup, render, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import FormBuilder from './FormBuilder'
import type { FormSchema } from './schema'

// Form.io writes into the schema it is given, so each test gets its own.
const newSchema = (): FormSchema => ({
  display: 'form',
  components: [{
    type: 'datagrid', key: 'lines', label: 'Lines', input: true, initEmpty: true, reorder: true,
    components: [{ type: 'textfield', key: 'item', label: 'Item', input: true }],
  }],
})

afterEach(cleanup)

async function openBuilder() {
  const saved = vi.fn<(schema: FormSchema) => void>()
  const schema = newSchema()
  const { container } = render(<LocaleProvider><FormBuilder schema={schema} onChange={saved} /></LocaleProvider>)
  const edit = (key: string) => {
    const box = container.querySelector(`.formio-component-${key}`)!.closest('.builder-component')!
    box.querySelector<HTMLElement>('[ref="editComponent"]')!.click()
  }
  await waitFor(() => expect(container.querySelector('.formio-component-item')).toBeTruthy(), { timeout: 5000 })
  // The builder draws twice while it starts; an edit of the first drawing would be lost.
  await new Promise((resolve) => setTimeout(resolve, 500))
  return { saved, edit, container }
}

async function setLabel(value: string) {
  // Form.io fills the dialog after it opens, and would overwrite an earlier edit.
  await new Promise((resolve) => setTimeout(resolve, 300))
  const input = await waitFor(() => {
    const found = document.querySelector<HTMLInputElement>('.component-edit-container input[name="data[label]"]')
    expect(found).toBeTruthy()
    return found!
  })
  input.value = value
  input.dispatchEvent(new Event('input', { bubbles: true }))
  await new Promise((resolve) => setTimeout(resolve, 300))
}

async function close(button: 'saveButton' | 'cancelButton') {
  document.querySelector<HTMLElement>(`.component-edit-container [ref="${button}"]`)!.click()
  await new Promise((resolve) => setTimeout(resolve, 200))
  // jsdom keeps the closed dialog in the document; the next one must be the only one.
  document.querySelectorAll('.egx-form-dialog').forEach((dialog) => dialog.remove())
}

test.each([false, true])('A column edit survives an edit of its grid (grid opened and closed first: %s)', async (openedFirst) => {
  const { saved, edit } = await openBuilder()
  if (openedFirst) { edit('lines'); await setLabel('Ignored'); await close('cancelButton') }
  edit('item'); await setLabel('Product'); await close('saveButton')
  edit('lines'); await setLabel('Order lines'); await close('saveButton')
  const grid = saved.mock.lastCall![0].components![0] as { label: string; components: { label: string }[] }
  expect(grid.label).toBe('Order lines')
  expect(grid.components[0].label).toBe('Product')
})
