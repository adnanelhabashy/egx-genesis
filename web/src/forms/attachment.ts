// Attachment (ADR-0028, issue #79): the Runtime's upload surface. The component posts the
// file to /api/attachments, shows the quarantine/scan state, and calls setValue(attachmentId)
// only after the scanner says Clean. Infected and Failed clear the value and show why. All
// labels are Arabic and English and Arabic renders right-to-left (ADR-0021).
import { Components, Formio } from '@formio/js/form'
import { csrfToken } from '../csrf'
import { languageInfo, t, type Locale, type StringKey } from '../i18n/strings'
import { paletteText } from './paletteLocale'

// @formio/js ships `any`-typed declarations, so the base class comes from the runtime
// registry under the members this component uses. Same unchecked cast as localisedText.ts.
interface AttachmentFieldBase {
  component: { key?: string; label?: string }
  key: string
  dataValue: unknown
  options?: { recordId?: string; startId?: string; entity?: string; lang?: Locale; taskId?: string }
  refs: Record<string, HTMLElement | HTMLElement[] | undefined>
  loadRefs(element: HTMLElement, refs: Record<string, 'single' | 'multiple'>): void
  addEventListener(element: HTMLElement | undefined, event: string,
    callback: (event?: Event) => void): void
  updateValue(value: unknown, flags?: Record<string, unknown>): boolean
  attach(element: HTMLElement): Promise<unknown>
}

const TextFieldBase = Components.components
  .textfield as unknown as abstract new (
  component: unknown, options: unknown, data: unknown) => AttachmentFieldBase

export type AttachmentState = 'idle' | 'uploading' | 'Quarantined' | 'Processing' | 'Clean' | 'Infected' | 'Failed'

const POLL_MS = 1_500

/** The field has no value yet in these states, so a submit now would lose the file. */
const BUSY_STATES: readonly AttachmentState[] = ['uploading', 'Quarantined', 'Processing']

/** True while any Attachment inside the host is still uploading, being scanned or being saved. */
export function hasPendingAttachment(host: Element | null): boolean {
  return host?.querySelector('[data-attachment-busy]') != null
}

function escapeHtml(value: unknown): string {
  return String(value ?? '').replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;')
}

function progressBar(progress: number): string {
  const value = Math.max(0, Math.min(100, Math.round(progress)))
  return `<div class="progress" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${value}">
    <div class="progress-bar" style="width:${value}%"></div>
  </div>`
}

/** The panel for one state; exported so the RTL/label contract is testable without a host. */
export function attachmentPanelMarkup(locale: Locale, state: AttachmentState, details: {
  fileName?: string
  progress?: number
  attachmentId?: string
  errorKey?: StringKey
  taskId?: string
} = {}): string {
  if (state === 'idle')
    return ''
  const name = details.fileName
    ? `<p class="small text-muted mb-1" data-attachment-file>${escapeHtml(details.fileName)}</p>`
    : ''
  switch (state) {
    case 'uploading':
      return `${name}<p>${t(locale, 'attachment.uploading')}</p>${progressBar(details.progress ?? 0)}`
    case 'Quarantined':
      return `${name}<p>${t(locale, 'attachment.quarantined')}</p>${progressBar(100)}`
    case 'Processing':
      return `${name}<p>${t(locale, 'attachment.processing')}</p>${progressBar(100)}`
    case 'Clean':
      return `${name}<p>${t(locale, 'attachment.clean')}</p>`
        + (details.attachmentId
          ? `<a class="btn btn-sm btn-outline-primary" href="/api/attachments/${encodeURIComponent(details.attachmentId)}${details.taskId ? `?taskId=${encodeURIComponent(details.taskId)}` : ''}">${t(locale, 'attachment.download')}</a>`
          : '')
    case 'Infected':
      return `${name}<p role="alert">${t(locale, 'attachment.infected')}</p>
        <button type="button" class="btn btn-sm btn-outline-secondary" data-attachment-retry>${t(locale, 'attachment.retry')}</button>`
    default:
      return `${name}<p role="alert">${t(locale, details.errorKey ?? 'attachment.uploadFailed')}</p>
        <button type="button" class="btn btn-sm btn-outline-secondary" data-attachment-retry>${t(locale, 'attachment.retry')}</button>`
  }
}

class AttachmentComponent extends TextFieldBase {
  private state: AttachmentState = 'idle'
  private fileName?: string
  private progress = 0
  private attachmentId?: string
  private errorKey?: StringKey
  private lastFile?: File

  static get builderInfo() {
    return {
      title: paletteText({ ar: 'مرفق', en: 'Attachment' }),
      icon: 'bi-paperclip',
      group: 'basic',
      weight: 70,
      schema: { type: 'attachment' },
    }
  }

  static schema() {
    return {
      type: 'attachment',
      input: true,
      key: 'attachment',
      label: paletteText({ ar: 'مرفق', en: 'Attachment' }),
      defaultValue: '',
    }
  }

  private locale(): Locale {
    return this.options?.lang === 'en' ? 'en' : 'ar'
  }

  // The id the record field stores is the Attachment id; the browser never chooses it.
  renderElement(): string {
    const id = escapeHtml(this.component.key ?? this.key)
    const locale = this.locale()
    return `<div class="egx-attachment" dir="${languageInfo[locale].direction}" lang="${languageInfo[locale].tag}" data-attachment-root>
      <label class="form-label" for="${id}-file">${t(locale, 'attachment.choose')}</label>
      <input ref="fileInput" id="${id}-file" class="form-control" type="file" accept=".pdf,.docx,.xlsx,.png,.jpg,.jpeg">
      <div ref="panel" data-attachment-panel aria-live="polite">${this.panelMarkup()}</div>
    </div>`
  }

  attach(element: HTMLElement): Promise<unknown> {
    this.loadRefs(element, { fileInput: 'single', panel: 'single' })
    const attached = super.attach(element)
    const fileInput = this.ref('fileInput')
    const panel = this.ref('panel')
    this.addEventListener(fileInput, 'change', () => {
      const file = fileInput instanceof HTMLInputElement ? fileInput.files?.[0] : undefined
      if (file) void this.startUpload(file)
    })
    this.addEventListener(panel, 'click', (event) => {
      const target = event?.target as HTMLElement | undefined
      if (!target?.closest('[data-attachment-retry]')) return
      if (this.lastFile) void this.startUpload(this.lastFile)
      else if (fileInput instanceof HTMLInputElement) fileInput.click()
    })
    if (typeof this.dataValue === 'string' && this.dataValue.trim())
      this.attachmentId = this.dataValue.trim()
    this.state = this.attachmentId ? 'Clean' : 'idle'
    this.renderPanel()
    // Form.io creates the element and attaches it a tick later; the marker lets a test
    // (and assistive technology) see that the file control is interactive.
    element.querySelector('[data-attachment-root]')?.setAttribute('data-attached', 'true')
    return attached
  }

  /** Updates the visible state; a Failed or Infected file never keeps an id in the record. */
  setUploadState(state: AttachmentState, details: {
    fileName?: string
    errorKey?: StringKey
    attachmentId?: string
  } = {}): void {
    this.state = state
    if (details.fileName !== undefined) this.fileName = details.fileName
    if (details.errorKey !== undefined) this.errorKey = details.errorKey
    if (details.attachmentId !== undefined) this.attachmentId = details.attachmentId
    if (state === 'Infected' || state === 'Failed') {
      this.attachmentId = undefined
      this.updateValue(undefined, { modified: true })
    }
    this.renderPanel()
  }

  private panelMarkup(): string {
    return attachmentPanelMarkup(this.locale(), this.state, {
      fileName: this.fileName,
      progress: this.progress,
      attachmentId: this.attachmentId,
      errorKey: this.errorKey,
      taskId: this.options?.taskId,
    })
  }

  private renderPanel(): void {
    const panel = this.ref('panel')
    if (!panel) return
    panel.innerHTML = this.panelMarkup()
    panel.toggleAttribute('data-attachment-busy', BUSY_STATES.includes(this.state))
  }

  // Form.io's loadRefs stores a `single` ref as the element itself, not an array.
  private ref(name: string): HTMLElement | undefined {
    const value = this.refs[name]
    return value instanceof HTMLElement ? value : value?.[0]
  }

  private endpoint(): string | null {
    const field = encodeURIComponent(this.component.key ?? this.key)
    const recordId = this.options?.recordId
    const startId = this.options?.startId
    const entity = this.options?.entity
    const taskId = this.options?.taskId ? `&taskId=${encodeURIComponent(this.options.taskId)}` : ''
    if (recordId) return `/api/attachments?recordId=${encodeURIComponent(recordId)}&field=${field}${taskId}`
    // A start-Form upload names its Entity; the server requires create and the field write
    // on it before anything is stored (#79 step 2).
    if (startId && entity)
      return `/api/attachments?startId=${encodeURIComponent(startId)}&entity=${encodeURIComponent(entity)}&field=${field}${taskId}`
    return null
  }

  private async startUpload(file: File): Promise<void> {
    const endpoint = this.endpoint()
    if (!endpoint) {
      this.setUploadState('Failed', { fileName: file.name, errorKey: 'attachment.unavailable' })
      return
    }
    this.lastFile = file
    this.progress = 0
    this.errorKey = undefined
    this.setUploadState('uploading', { fileName: file.name })

    let token: string
    try {
      token = await csrfToken()
    } catch {
      this.setUploadState('Failed', { errorKey: 'attachment.uploadFailed' })
      return
    }

    const body = new FormData()
    body.append('file', file)
    const request = new XMLHttpRequest()
    request.open('POST', endpoint)
    request.setRequestHeader('X-CSRF-Token', token)
    request.upload.onprogress = (event) => {
      if (!event.lengthComputable) return
      this.progress = event.total === 0 ? 0 : (event.loaded / event.total) * 100
      this.renderPanel()
    }
    request.onerror = () =>
      this.setUploadState('Failed', { errorKey: 'attachment.uploadFailed' })
    request.onload = () => {
      const response = parseJson(request.responseText)
      if (request.status === 201 && typeof response?.id === 'string') {
        void this.poll(response.id)
        return
      }
      this.setUploadState('Failed', { errorKey: refusalKey(response?.code) })
    }
    request.send(body)
  }

  // One status read per tick; an unresolved Quarantined state schedules the next one.
  private async poll(id: string): Promise<void> {
    this.attachmentId = id
    this.setUploadState('Quarantined')
    let state: string | undefined
    let documentState: string | undefined
    try {
      const statusQuery = this.options?.taskId ? `?taskId=${encodeURIComponent(this.options.taskId)}` : ''
      const response = await fetch(`/api/attachments/${encodeURIComponent(id)}/status${statusQuery}`, {
        credentials: 'same-origin',
      })
      if (response.status === 404) {
        this.setUploadState('Failed', { errorKey: 'attachment.uploadFailed' })
        return
      }
      const body: unknown = await response.json().catch(() => undefined)
      state = typeof body === 'object' && body !== null && 'scanState' in body
        && typeof body.scanState === 'string' ? body.scanState : undefined
      documentState = typeof body === 'object' && body !== null && 'documentState' in body
        && typeof body.documentState === 'string' ? body.documentState : undefined
    } catch {
      this.setUploadState('Failed', { errorKey: 'attachment.uploadFailed' })
      return
    }
    if (this.attachmentId !== id) return
    if (state === 'Clean' && documentState === 'Processing') {
      this.setUploadState('Processing', { attachmentId: id })
      setTimeout(() => { void this.poll(id) }, POLL_MS)
      return
    }
    if (state === 'Clean' && documentState === 'Failed') {
      this.setUploadState('Failed', { errorKey: 'attachment.uploadFailed' })
      return
    }
    if (state === 'Clean') {
      this.updateValue(id, { modified: true })
      this.setUploadState('Clean', { attachmentId: id })
      return
    }
    if (state === 'Infected') {
      this.setUploadState('Infected')
      return
    }
    if (state === 'Failed') {
      this.setUploadState('Failed', { errorKey: 'attachment.failed' })
      return
    }
    setTimeout(() => { void this.poll(id) }, POLL_MS)
  }
}

function parseJson(text: string): { id?: unknown; code?: unknown } | undefined {
  try {
    const parsed: unknown = JSON.parse(text)
    return typeof parsed === 'object' && parsed !== null ? parsed as { id?: unknown; code?: unknown } : undefined
  } catch {
    return undefined
  }
}

function refusalKey(code: unknown): StringKey {
  switch (code) {
    case 'unsupported_type': return 'attachment.unsupported'
    case 'payload_too_large':
    case 'zip_limit_exceeded':
    case 'active_content':
    case 'quota_exceeded': return 'attachment.rejected'
    case 'rate_limited': return 'attachment.rateLimited'
    default: return 'attachment.uploadFailed'
  }
}

/** Registers the Attachment component platform-wide (ADR-0003 custom pattern). */
export function registerAttachmentComponent(): void {
  const plugin = { components: { attachment: AttachmentComponent } }
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use(plugin)
}
