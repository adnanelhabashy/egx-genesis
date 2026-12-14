// Regenerates src/forms/vendor/*.scoped.css from the pinned bootstrap and @formio/js packages.
// Run after upgrading either dependency: node scripts/scope-formio-css.mjs
// Scopes Bootstrap 5 and Form.io's bare global utilities to .form-area (ADR-0021, #360).
// Bootstrap ships !important utilities (.bg-secondary, .px-4, ...) and Form.io ships a global
// .hidden { display: none !important }; unscoped they override the shell's Tailwind utilities.
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { join } from 'node:path'

const webRoot = fileURLToPath(new URL('../', import.meta.url))
const outDir = join(webRoot, 'src/forms/vendor')

function scopeSelectors(selectors, onlyGlobalUtilities = false) {
  return selectors.split(',').map((part) => {
    const selector = part.trim().replace(/:root\b/g, '.form-area')
    if (onlyGlobalUtilities) {
      return /^\.(hidden|align-center|justify-center)$/.test(selector) ? `.form-area ${selector}` : selector
    }
    if (/^\[data-bs-theme=(light|dark)\]$/.test(selector)) return '.form-area'
    if (selector.startsWith('[data-bs-theme=')) return `.form-area ${selector}`
    if (selector === '*') return '.form-area, .form-area *'
    if (selector.startsWith('*::')) return `.form-area ${selector}`
    if (selector === 'body' || selector.startsWith('body ')) return selector.replace(/^body\b/, '.form-area')
    return `.form-area ${selector}`
  }).join(', ')
}

function scopeCssBlock(css, { onlyGlobalUtilities = false, inKeyframes = false } = {}) {
  let out = ''
  let index = 0
  while (index < css.length) {
    const brace = css.indexOf('{', index)
    if (brace === -1) { out += css.slice(index); break }
    const header = css.slice(index, brace).trim()
    let depth = 1
    let end = brace + 1
    while (end < css.length && depth > 0) {
      if (css[end] === '{') depth += 1
      else if (css[end] === '}') depth -= 1
      end += 1
    }
    const body = css.slice(brace + 1, end - 1)
    if (header.startsWith('@keyframes') || header.startsWith('@-') || header.startsWith('@font-face') || header.startsWith('@property')) {
      out += `${header}{${body}}`
    } else if (header.startsWith('@media') || header.startsWith('@supports') || header.startsWith('@container')) {
      out += `${header}{${scopeCssBlock(body, { onlyGlobalUtilities, inKeyframes })}}`
    } else if (header.startsWith('@')) {
      out += `${header}{${body}}`
    } else {
      out += `${inKeyframes ? header : scopeSelectors(header, onlyGlobalUtilities)}{${body}}`
    }
    index = end
  }
  return out
}

mkdirSync(outDir, { recursive: true })
const readPackageCss = (relativePath) => readFileSync(join(webRoot, 'node_modules', relativePath), 'utf8')
  .replace(/\/\*[\s\S]*?\*\//g, '')

writeFileSync(join(outDir, 'bootstrap.rtl.scoped.css'), scopeCssBlock(readPackageCss('bootstrap/dist/css/bootstrap.rtl.min.css')))
writeFileSync(join(outDir, 'formio.form.scoped.css'), scopeCssBlock(readPackageCss('@formio/js/dist/formio.form.css'), { onlyGlobalUtilities: true }))
writeFileSync(join(outDir, 'formio.builder.scoped.css'), scopeCssBlock(readPackageCss('@formio/js/dist/formio.builder.css'), { onlyGlobalUtilities: true }))
