import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'
import { resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = fileURLToPath(new URL('.', import.meta.url))

export default defineConfig({
  plugins: [react()],
  build: {
    rollupOptions: {
      input: {
        main: resolve(here, 'index.html'),
        uirtl: resolve(here, 'ui-rtl.html'),
      },
    },
  },
  test: {
    environment: 'jsdom',
  },
})
