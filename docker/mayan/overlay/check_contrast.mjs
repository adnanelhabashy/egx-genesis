#!/usr/bin/env node
// WCAG 2.2 AA check for the Genesis Mayan overlay palette (docker/mayan/overlay CSS).
// Reads the light and dark token blocks and asserts text >= 4.5:1, UI borders/focus >= 3:1.
import { readFileSync } from 'node:fs'

const css = readFileSync(new URL('./egx_mayan_overlay/static/egx_overlay/css/genesis.css', import.meta.url), 'utf8')
const lightBlock = css.slice(css.indexOf(':root {'), css.indexOf('[data-bs-theme="dark"] {'))
const darkBlock = css.slice(css.indexOf('[data-bs-theme="dark"] {'), css.indexOf('/* Bootstrap 5 token bridge */'))

function tokens(block) {
  const map = {}
  for (const match of block.matchAll(/--([a-z-]+):\s*(#[0-9a-fA-F]{6})\s*;/g)) map[match[1]] = match[2]
  return map
}
function luminance(hex) {
  const [r, g, b] = [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16) / 255)
    .map(c => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4))
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}
function contrast(a, b) {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x)
  return (hi + 0.05) / (lo + 0.05)
}

const light = tokens(lightBlock)
const dark = tokens(darkBlock)
const brand = { 'brand-panel-start': '#09131f', 'brand-panel-mid': '#0d2b31', 'brand-panel-end': '#0f766e', 'brand-text': '#f8fafc', 'brand-muted': '#f8fafc' }

const checks = [
  // [scheme, label, fg, bg, minimum]
  ['light', 'body text on background', light['egx-fg'], light['egx-bg'], 4.5],
  ['light', 'body text on card', light['egx-fg'], light['egx-card'], 4.5],
  ['light', 'muted text on background', light['egx-muted-fg'], light['egx-bg'], 4.5],
  ['light', 'muted text on muted', light['egx-muted-fg'], light['egx-muted'], 4.5],
  ['light', 'link on background', light['egx-link'], light['egx-bg'], 4.5],
  ['light', 'link on card', light['egx-link'], light['egx-card'], 4.5],
  ['light', 'primary button text', light['egx-primary-fg'], light['egx-primary'], 4.5],
  ['light', 'primary button hover text', light['egx-primary-fg'], light['egx-primary-hover'], 4.5],
  ['light', 'control border on card', light['egx-control'], light['egx-card'], 3],
  ['light', 'brand text on panel start', brand['brand-text'], brand['brand-panel-start'], 4.5],
  ['light', 'brand text on panel end', brand['brand-text'], brand['brand-panel-end'], 4.5],
  ['light', 'brand muted on panel end', brand['brand-muted'], brand['brand-panel-end'], 4.5],
  ['dark', 'body text on background', dark['egx-fg'], dark['egx-bg'], 4.5],
  ['dark', 'body text on card', dark['egx-fg'], dark['egx-card'], 4.5],
  ['dark', 'muted text on background', dark['egx-muted-fg'], dark['egx-bg'], 4.5],
  ['dark', 'muted text on card', dark['egx-muted-fg'], dark['egx-card'], 4.5],
  ['dark', 'link on background', dark['egx-link'], dark['egx-bg'], 4.5],
  ['dark', 'link on card', dark['egx-link'], dark['egx-card'], 4.5],
  ['dark', 'primary button text', dark['egx-primary-fg'], dark['egx-primary'], 4.5],
  ['dark', 'primary button hover text', dark['egx-primary-fg'], dark['egx-primary-hover'], 4.5],
  ['dark', 'control border on card', dark['egx-control'], dark['egx-card'], 3],
]

let failed = 0
for (const [scheme, label, fg, bg, minimum] of checks) {
  if (!fg || !bg) {
    console.log(`MISSING ${scheme} ${label} (${fg} on ${bg})`)
    failed++
    continue
  }
  const ratio = contrast(fg, bg)
  const ok = ratio >= minimum
  console.log(`${ok ? 'PASS' : 'FAIL'} ${scheme} ${label}: ${ratio.toFixed(2)}:1 (min ${minimum}:1)`)
  if (!ok) failed++
}
console.log(failed === 0 ? 'contrast: PASS' : `contrast: FAIL (${failed})`)
process.exit(failed === 0 ? 0 : 1)
