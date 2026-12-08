// Browser-side runner of the shared validation parity corpus
// (forms/validation-cases.json). Creates a one-component Form with the
// platform options (noeval), sets the case's value, submits and maps Form.io's
// error messages onto the canonical rule keys Form.io itself uses in its error
// catalog (@formio/core process/validation/i18n/en.js). The corpus runs in the
// default English locale; the platform's Arabic strings are a translation
// layer away and irrelevant to parity.
import { Formio } from '@formio/js/form'
import { formioOptions } from './options'

export interface CorpusComponent {
  type: string
  key: string
  label: string
  validate?: Record<string, unknown>
}

function isCorpusComponent(value: unknown): value is CorpusComponent {
  if (typeof value !== 'object' || value === null) return false
  const candidate = value as Record<string, unknown>
  return typeof candidate.type === 'string' && typeof candidate.key === 'string'
}

interface FormioError {
  message: string
}

function isFormioError(value: unknown): value is FormioError {
  return typeof value === 'object' && value !== null && 'message' in value
}

// Message tail (after the field label) → canonical rule key, per EN_ERRORS.
const MESSAGE_TAILS: Array<[RegExp, string]> = [
  [/^is required$/, 'required'],
  [/^must have at least \d+ characters\.$/, 'minLength'],
  [/^must have no more than \d+ characters\.$/, 'maxLength'],
  [/^does not match the pattern .+$/, 'pattern'],
  [/^must be a valid email\.$/, 'invalid_email'],
  [/^cannot be less than .+\.$/, 'min'],
  [/^cannot be greater than .+\.$/, 'max'],
  [/^is not a valid day\.$/, 'invalid_day'],
  [/^is not a valid date\.$/, 'invalid_date'],
]

function canonicalKey(message: string, label: string): string {
  const tail = label && message.startsWith(label) ? message.slice(label.length).trim() : message
  const match = MESSAGE_TAILS.find(([pattern]) => pattern.test(tail))
  return match ? match[1] : `unmapped:${message}`
}

// Offscreen (not display:none) so widgets that measure layout still work.
const HOST_STYLE = 'position:absolute;left:-10000px;top:0;width:600px;'

/** Runs one corpus case; returns the canonical rule keys that fired. */
export async function runValidationCase(component: unknown, value: unknown): Promise<string[]> {
  if (!isCorpusComponent(component)) {
    return Promise.reject(new Error('corpus case component must have string type and key'))
  }
  const label = typeof component.label === 'string' ? component.label : component.key
  const host = document.createElement('div')
  host.setAttribute('style', HOST_STYLE)
  document.body.appendChild(host)
  try {
    const form = await Formio.createForm(
      host,
      { display: 'form', components: [component] },
      formioOptions(),
    )
    await form.setSubmission({ data: { [component.key]: value } })
    await form.submit().catch(() => undefined) // invalid values reject; errors land on form.errors
    const errors = (form as unknown as { errors?: unknown[] }).errors ?? []
    return errors.filter(isFormioError).map((error) => canonicalKey(error.message, label))
  } finally {
    host.remove()
  }
}
