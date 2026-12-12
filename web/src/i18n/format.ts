import type { Locale } from './strings'

// Western digits and Gregorian calendar in both locales; dates render in the viewer's local time.
const dateFormats: Record<Locale, Intl.DateTimeFormat> = {
  ar: new Intl.DateTimeFormat('ar-EG-u-nu-latn-ca-gregory', { dateStyle: 'medium', timeStyle: 'short' }),
  en: new Intl.DateTimeFormat('en-GB', { dateStyle: 'medium', timeStyle: 'short' }),
}

const numberFormats: Record<Locale, Intl.NumberFormat> = {
  ar: new Intl.NumberFormat('ar-EG-u-nu-latn'),
  en: new Intl.NumberFormat('en-GB'),
}

export function formatDate(locale: Locale, value: string | number | Date): string {
  return dateFormats[locale].format(new Date(value))
}

export function formatNumber(locale: Locale, value: number): string {
  return numberFormats[locale].format(value)
}
