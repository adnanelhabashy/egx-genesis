import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { expect, test } from 'vitest'

const srcRoot = join(import.meta.dirname, '..')
const excludedDirs = new Set(['forms', 'ui-rtl'])
const physicalPrefixes = [
  'ml-(?=[\\w./[-])', 'mr-(?=[\\w./[-])', 'pl-(?=[\\w./[-])', 'pr-(?=[\\w./[-])',
  'left-(?=[\\w./[-])', 'right-(?=[\\w./[-])',
  'text-left(?=$|[\\s"\'])', 'text-right(?=$|[\\s"\'])',
  'float-left(?=$|[\\s"\'])', 'float-right(?=$|[\\s"\'])',
  'border-l(?=$|[-\\d\\s"\'])', 'border-r(?=$|[-\\d\\s"\'])',
  'rounded-l(?=$|[-\\d\\s"\'])', 'rounded-r(?=$|[-\\d\\s"\'])',
  'rounded-tl(?=$|[-\\d\\s"\'])', 'rounded-tr(?=$|[-\\d\\s"\'])',
  'rounded-bl(?=$|[-\\d\\s"\'])', 'rounded-br(?=$|[-\\d\\s"\'])',
  'origin-left(?=$|[\\s"\'])', 'origin-right(?=$|[\\s"\'])',
  'scroll-ml-(?=[\\w./[-])', 'scroll-mr-(?=[\\w./[-])',
  'scroll-pl-(?=[\\w./[-])', 'scroll-pr-(?=[\\w./[-])',
]

const physicalClass = new RegExp(
  `(?:^|[\\s"'":{])(?:[a-z0-9-]+:)*(?:${physicalPrefixes.join('|')})`,
)
const physicalCssDecl = /\b(?:left|right|margin-left|margin-right|padding-left|padding-right|border-left|border-right)\s*:/

function sourceFiles(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    if (entry.isDirectory()) return excludedDirs.has(entry.name) ? [] : sourceFiles(join(dir, entry.name))
    return /\.(?:ts|tsx|css)$/.test(entry.name) ? [join(dir, entry.name)] : []
  })
}

test('No_physical_left_right_classes_outside_forms', () => {
  const offenders: string[] = []
  for (const file of sourceFiles(srcRoot)) {
    if (file.endsWith('rtl-guard.test.ts')) continue
    const lines = readFileSync(file, 'utf8').split('\n')
    lines.forEach((line, index) => {
      if (physicalClass.test(line) || (file.endsWith('.css') && physicalCssDecl.test(line))) {
        offenders.push(`${relative(srcRoot, file)}:${index + 1}: ${line.trim()}`)
      }
    })
  }
  expect(offenders, 'Use logical Tailwind classes (ms-/me-/ps-/pe-/start-/end-) instead').toEqual([])
})

test('Physical_class_detector_catches_variants_and_arbitrary_values', () => {
  for (const sample of ['ml-4', 'md:mr-2', 'rtl:left-0', 'pr-[10px]', 'border-r', 'rounded-l-md', 'text-right']) {
    expect(physicalClass.test(`"${sample}"`), sample).toBe(true)
  }
  for (const sample of ['ms-4', 'md:me-2', 'start-0', 'pe-[10px]', 'border-ring', 'rounded-md', 'border-radius: 4px']) {
    expect(physicalClass.test(`"${sample}"`), sample).toBe(false)
  }
})
