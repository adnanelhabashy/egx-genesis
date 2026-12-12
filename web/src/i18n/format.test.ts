import { expect, test } from 'vitest'
import { formatDate, formatNumber } from './format'

test('Locale_formats_dates_and_numbers', () => {
  // 2026-12-12 15:04:05 UTC
  const utc = '2026-12-12T15:04:05.000Z'
  const arDate = formatDate('ar', utc)
  const enDate = formatDate('en', new Date(utc))
  expect(arDate).not.toMatch(/[٠-٩]/)
  expect(enDate).not.toMatch(/[٠-٩]/)
  expect(arDate).toMatch(/12\u200f?\/12\u200f?\/2026/)
  expect(enDate).toMatch(/12 Dec 2026/)
  expect(formatDate('ar', Date.parse(utc))).toBe(arDate)

  expect(formatNumber('ar', 1234567.89)).not.toMatch(/[٠-٩]/)
  expect(formatNumber('ar', 1234567.89)).toBe(formatNumber('en', 1234567.89))
  expect(formatNumber('ar', 1234.5)).toBe('1,234.5')
  expect(formatNumber('en', 0)).toBe('0')
})
