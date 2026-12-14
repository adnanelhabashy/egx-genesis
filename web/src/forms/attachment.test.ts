import { afterEach, describe, expect, test, vi } from 'vitest'
import { Formio } from '@formio/js/form'
import { registerAttachmentComponent, type AttachmentState } from './attachment'

interface AttachmentSurface {
  setUploadState: (state: AttachmentState, details?: {
    fileName?: string
    errorKey?: string
    attachmentId?: string
  }) => void
  getValue: () => unknown
}

async function mount(lang: 'ar' | 'en') {
  registerAttachmentComponent()
  const host = document.createElement('div')
  document.body.appendChild(host)
  const form = await Formio.createForm(host, {
    components: [{ type: 'attachment', key: 'disclosure', label: 'Disclosure', input: true }],
  }, { lang })
  const component = form.getComponent('disclosure') as unknown as AttachmentSurface
  // Form.io renders the custom element after createForm resolves.
  await vi.waitFor(() => expect(host.querySelector('[data-attachment-root][data-attached]')).not.toBeNull())
  return { host, form: form as unknown as { destroy: () => void }, component }
}

describe('Attachment component', () => {
  afterEach(() => {
    document.body.innerHTML = ''
  })

  test('Component_states_rtl renders every scan state in Arabic RTL and English LTR', async () => {
    const arabic = await mount('ar')
    const root = arabic.host.querySelector('[data-attachment-root]')
    expect(root?.getAttribute('dir')).toBe('rtl')
    expect(root?.querySelector('label')?.textContent).toContain('اختر ملفًا')

    const states: [AttachmentState, string][] = [
      ['uploading', 'جارٍ رفع الملف…'],
      ['Quarantined', 'الملف قيد الفحص.'],
      ['Clean', 'الملف جاهز.'],
      ['Infected', 'الملف مصاب ولم يُحفظ.'],
      ['Failed', 'فشل فحص الملف ولم يُحفظ.'],
    ]
    for (const [state, label] of states) {
      arabic.component.setUploadState(state, { fileName: 'مرفق.pdf', errorKey: 'attachment.failed' })
      expect(arabic.host.querySelector('[data-attachment-panel]')?.textContent).toContain(label)
    }
    arabic.form.destroy()

    const english = await mount('en')
    expect(english.host.querySelector('[data-attachment-root]')?.getAttribute('dir')).toBe('ltr')
    english.component.setUploadState('Quarantined')
    expect(english.host.querySelector('[data-attachment-panel]')?.textContent)
      .toContain('The file is being scanned.')
    english.form.destroy()
  })

  test('Failed_state_shown clears the value, explains why and offers Retry', async () => {
    const { host, form, component } = await mount('en')
    component.setUploadState('Failed', { fileName: 'broken.pdf', errorKey: 'attachment.failed' })

    const panel = host.querySelector('[data-attachment-panel]')
    expect(panel?.textContent).toContain('broken.pdf')
    expect(panel?.textContent).toContain('The file could not be scanned and was not saved.')
    expect(panel?.querySelector('[data-attachment-retry]')?.textContent).toContain('Retry')
    // A file that did not pass scanning never reaches the Business Record.
    expect(component.getValue()).toBeFalsy()
    form.destroy()
  })
})
