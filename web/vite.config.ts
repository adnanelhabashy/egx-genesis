import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import { defineConfig } from 'vitest/config'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { pdfjsAssets } from './pdfjs-assets.ts'

const here = fileURLToPath(new URL('.', import.meta.url))

// A deployment builds one bundle per role (ADR-0025): the Runtime and the Studio, each served
// under its own prefix by the load balancer. Unset, the dev build keeps every entry.
const bundleBase = process.env.EGX_BUNDLE_BASE ?? '/'
const bundleEntry = process.env.EGX_BUNDLE_ENTRY

export default defineConfig({
  plugins: [react(), tailwindcss(), pdfjsAssets()],
  base: bundleBase,
  // dragula (via @formio/js) reads the Node-style `global` at module load; browsers have
  // `globalThis`. Without this the shared chunk throws before React mounts.
  define: { global: 'globalThis' },
  build: {
    rollupOptions: {
      input: bundleEntry
        ? { main: resolve(here, bundleEntry), sign: resolve(here, 'sign.html') }
        : {
            studio: resolve(here, 'studio.html'),
            runtime: resolve(here, 'runtime.html'),
            sign: resolve(here, 'sign.html'),
            uirtl: resolve(here, 'ui-rtl.html'),
          },
    },
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test-setup.ts'],
  },
})
