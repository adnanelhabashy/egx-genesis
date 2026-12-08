import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = fileURLToPath(new URL('.', import.meta.url))

// A deployment builds one bundle per role (ADR-0025): the Runtime and the Studio, each served
// under its own prefix by the load balancer. Unset, the dev build keeps every entry.
const bundleBase = process.env.EGX_BUNDLE_BASE ?? '/'
const bundleEntry = process.env.EGX_BUNDLE_ENTRY

export default defineConfig({
  plugins: [react()],
  base: bundleBase,
  build: {
    rollupOptions: {
      input: bundleEntry
        ? { main: resolve(here, bundleEntry) }
        : {
            main: resolve(here, 'index.html'),
            uirtl: resolve(here, 'ui-rtl.html'),
          },
    },
  },
  test: {
    environment: 'jsdom',
  },
})
