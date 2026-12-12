import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join, relative } from 'node:path'
import { expect, test } from 'vitest'
import { keys, strings, resolveLocale } from './strings'

test('Strings_have_both_languages', () => {
  for (const key of keys) {
    expect(strings[key].ar.trim(), `${key}.ar`).not.toBe('')
    expect(strings[key].en.trim(), `${key}.en`).not.toBe('')
  }
})

test('Locale_resolution_order', () => {
  expect(resolveLocale('ar', ['en-US', 'en'])).toBe('ar')
  expect(resolveLocale('en', ['ar-EG', 'ar'])).toBe('en')
  expect(resolveLocale(null, ['ar-EG', 'en-US'])).toBe('ar')
  expect(resolveLocale(null, ['en-GB', 'ar-EG'])).toBe('en')
  expect(resolveLocale('fr', ['fr-FR', 'ar-SA'])).toBe('ar')
  expect(resolveLocale(null, [])).toBe('en')
  expect(resolveLocale(null, ['fr-FR', 'de-DE'])).toBe('en')
})

test('No_hardcoded_dir', () => {
  const srcRoot = join(process.cwd(), 'src')
  const hardcoded = /\b(?:dir|lang)\s*[:=]\s*['"](?:rtl|ltr|ar|en)['"](?!\s*\|)/
  const walk = (dir: string): string[] =>
    readdirSync(dir).flatMap((entry) => {
      const full = join(dir, entry)
      if (statSync(full).isDirectory()) return entry === 'ui-rtl' ? [] : walk(full)
      return /\.tsx?$/.test(entry) && !entry.endsWith('.test.ts') ? [full] : []
    })

  const offenders = walk(srcRoot)
    .filter((file) => hardcoded.test(readFileSync(file, 'utf8')))
    .map((file) => relative(srcRoot, file))

  expect(offenders).toEqual([])
})
