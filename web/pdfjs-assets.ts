import { createReadStream, readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Plugin } from 'vite'

const root = fileURLToPath(new URL('./node_modules/pdfjs-dist', import.meta.url))
const { version } = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8')) as { version: string }
// The version keeps the name unique, because assets are served as immutable.
const folder = `assets/pdfjs-${version}`

/** pdf.js asks for its character maps, fonts and image decoders by file name, so they cannot be
 * content-hashed imports. Only the plain JavaScript decoders ship: the CSP refuses WebAssembly. */
function files(): string[] {
  return ['cmaps', 'standard_fonts', 'wasm']
    .flatMap((name) => readdirSync(join(root, name)).map((file) => `${name}/${file}`))
    .filter((file) => !file.startsWith('wasm/') || /_nowasm_fallback\.js$|LICENSE/.test(file))
}

/** Bundles the files pdf.js loads while it draws, so drawing works offline (#185). */
export function pdfjsAssets(): Plugin {
  return {
    name: 'egx-pdfjs-assets',
    config: () => ({ define: { __PDFJS_ASSETS__: JSON.stringify(folder) } }),
    generateBundle() {
      for (const file of files())
        this.emitFile({ type: 'asset', fileName: `${folder}/${file}`, source: readFileSync(join(root, file)) })
    },
    configureServer(server) {
      const known = new Set(files())
      server.middlewares.use((request, response, next) => {
        const file = (request.url ?? '').split('?')[0].split(`/${folder}/`)[1]
        if (!file || !known.has(file)) return next()
        if (file.endsWith('.js')) response.setHeader('Content-Type', 'text/javascript')
        createReadStream(join(root, file)).pipe(response)
      })
    },
  }
}
