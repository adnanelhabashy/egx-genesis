import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'
import { resolve } from 'node:path'

export default defineConfig({
  plugins: [react()],
  build: {
    rollupOptions: {
      input: {
        main: resolve(__dirname, 'index.html'),
        uirtl: resolve(__dirname, 'ui-rtl.html'),
      },
    },
  },
  test: {
    environment: 'jsdom',
  },
})
