import { afterEach, describe, expect, test } from 'vitest'
import { Formio } from '@formio/js/form'
import { registerLocalisedTextComponent } from './localisedText'

describe('Localised Text component', () => {
  afterEach(() => {
    document.body.innerHTML = ''
  })

  test('Component_rtl_ltr renders Arabic RTL and English LTR, each labelled', async () => {
    registerLocalisedTextComponent()
    const host = document.createElement('div')
    document.body.appendChild(host)

    const form = await Formio.createForm(host, {
      components: [{ type: 'localisedText', key: 'title', label: 'Title', requiredLanguages: 'both' }],
    }, {
      submission: { data: { title: { ar: 'قرار جديد', en: 'New decision' } } },
    })

    const arabic = host.querySelector<HTMLInputElement>('input[lang="ar"]')
    const english = host.querySelector<HTMLInputElement>('input[lang="en"]')
    expect(arabic?.getAttribute('dir')).toBe('rtl')
    expect(english?.getAttribute('dir')).toBe('ltr')
    expect(arabic?.value).toBe('قرار جديد')
    expect(english?.value).toBe('New decision')
    expect(host.querySelector(`label[for="${arabic!.id}"]`)?.textContent).toContain('العربية')
    expect(host.querySelector(`label[for="${english!.id}"]`)?.textContent).toContain('English')

    form.destroy()
  })

  test('Typed_values_reach_the_submission for both languages', async () => {
    registerLocalisedTextComponent()
    const host = document.createElement('div')
    document.body.appendChild(host)

    const form = await Formio.createForm(host, {
      components: [{ type: 'localisedText', key: 'title', label: 'Title', requiredLanguages: 'both' }],
    })

    const arabic = host.querySelector<HTMLInputElement>('input[lang="ar"]')!
    const english = host.querySelector<HTMLInputElement>('input[lang="en"]')!
    arabic.value = 'ملخص'
    arabic.dispatchEvent(new Event('input', { bubbles: true }))
    english.value = 'Summary'
    english.dispatchEvent(new Event('input', { bubbles: true }))

    expect(form.submission.data.title).toEqual({ ar: 'ملخص', en: 'Summary' })

    form.destroy()
  })
})
