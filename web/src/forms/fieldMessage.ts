// The server answers some field errors with a code; a person reads a sentence instead (#528).
import { t, type Locale, type StringKey } from '../i18n/strings'

const sentences = new Map<string, StringKey>([
  ['required', 'field.required'],
  ['Required.', 'field.required'],
  ['invalid_attachment', 'field.invalidAttachment'],
  ['attachment_not_bindable', 'field.invalidAttachment'],
])

/** The sentence for a known code; any other message is shown as it is. */
export function fieldMessage(locale: Locale, message: string): string {
  const key = sentences.get(message)
  return key ? t(locale, key) : message
}
