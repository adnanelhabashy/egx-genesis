import { afterEach, describe, expect, test, vi } from 'vitest'
import { Formio } from '@formio/js/form'
import { registerPluginComponents } from '../pluginComponents'

interface StarsSurface {
  getValue: () => unknown
}

interface StarsFormSurface {
  destroy: () => void
  submission: { data: Record<string, unknown> }
}

async function mount(component: Record<string, unknown> = {}, options: Record<string, unknown> = {}) {
  registerPluginComponents()
  const host = document.createElement('div')
  document.body.appendChild(host)
  const form = await Formio.createForm(host, {
    components: [{ type: 'stars', key: 'rating', label: 'Rating', ...component }],
  }, options)
  await vi.waitFor(() => expect(host.querySelector('fieldset.egx-stars')).not.toBeNull())
  const componentInstance = form.getComponent('rating') as unknown as StarsSurface
  return { host, form: form as unknown as StarsFormSurface, component: componentInstance }
}

function radio(host: HTMLElement, value: string): HTMLInputElement {
  return host.querySelector<HTMLInputElement>(`input[type="radio"][value="${value}"]`)!
}

describe('Stars component', () => {
  afterEach(() => {
    document.body.innerHTML = ''
    vi.unstubAllGlobals()
  })

  test('renders native radios with localized option names and a group label', async () => {
    const arabic = await mount({ label: 'التقييم' }, { lang: 'ar' })
    const arabicGroup = arabic.host.querySelector('fieldset.egx-stars')!
    expect(arabicGroup.getAttribute('dir')).toBe('rtl')
    expect(arabic.host.querySelector('legend')?.textContent).toContain('التقييم')
    expect(arabic.host.querySelectorAll('input[type="radio"]').length).toBe(6)
    expect(arabic.host.querySelector('label[for="rating-3"]')?.textContent).toBe('3 من 5')
    expect(arabic.host.querySelector('label[for="rating-none"]')?.textContent).toBe('بدون تقييم')
    arabic.form.destroy()

    const english = await mount({}, { lang: 'en' })
    const englishGroup = english.host.querySelector('fieldset.egx-stars')!
    expect(englishGroup.getAttribute('dir')).toBe('ltr')
    expect(english.host.querySelector('legend')?.textContent).toContain('Rating')
    expect(english.host.querySelectorAll('input[type="radio"]').length).toBe(6)
    expect(english.host.querySelector('label[for="rating-3"]')?.textContent).toBe('3 of 5')
    expect(english.host.querySelector('label[for="rating-none"]')?.textContent).toBe('No rating')
    english.form.destroy()
  })

  test('stores an integer number and clears to null', async () => {
    const { host, form, component } = await mount()
    const four = radio(host, '4')
    four.click()

    expect(component.getValue()).toBe(4)
    expect(typeof component.getValue()).toBe('number')
    await vi.waitFor(() => expect(form.submission.data.rating).toBe(4))

    radio(host, '').click()
    expect(component.getValue()).toBeNull()
    form.destroy()
  })

  test('required has no clear choice and a disabled field disables every control', async () => {
    const required = await mount({ validate: { required: true } }, { lang: 'en' })
    expect(required.host.querySelectorAll('input[type="radio"]').length).toBe(5)
    expect(required.host.querySelector('input[value=""]')).toBeNull()
    required.form.destroy()

    const disabled = await mount({ disabled: true }, { lang: 'en' })
    const radios = Array.from(disabled.host.querySelectorAll<HTMLInputElement>('input[type="radio"]'))
    expect(radios.length).toBe(6)
    expect(radios.every((input) => input.disabled)).toBe(true)
    disabled.form.destroy()
  })

  test('escapes the field label and options never contain scripts', async () => {
    const { host, form } = await mount({
      label: '<img src=x onerror="window.__egxStarsCanary=1">',
    }, { lang: 'en' })

    expect(host.querySelector('img')).toBeNull()
    expect(host.querySelector('legend')?.textContent).toContain('<img src=x')
    expect(Reflect.get(window, '__egxStarsCanary')).toBeUndefined()
    form.destroy()
  })
})
