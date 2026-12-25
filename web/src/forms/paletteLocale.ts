// The builder palette shows one language at a time: Arabic text in the Arabic (RTL) Studio,
// English text in the English (LTR) Studio. Form.io reads component titles from static
// getters, so the language is set here just before the builder is created.
export type PaletteLocale = 'ar' | 'en'

let current: PaletteLocale = 'en'

export function setPaletteLocale(locale: PaletteLocale): void {
  current = locale
}

export function paletteText(text: Record<PaletteLocale, string>): string {
  return text[current]
}

/** The Data Grid component's palette title (#378). */
export const datagridTitle: Record<PaletteLocale, string> = {
  ar: 'شبكة البيانات',
  en: 'Data Grid',
}
