// Draws one PDF page in the browser, for a Genesis without an archive system (ADR-0060): the
// server authorizes and sends the exact PDF, and nothing here can change what gets signed.
// The legacy build keeps older office browsers working.
import { getDocument, GlobalWorkerOptions } from 'pdfjs-dist/legacy/build/pdf.mjs'
import PdfWorker from 'pdfjs-dist/legacy/build/pdf.worker.min.mjs?worker'

declare const __PDFJS_ASSETS__: string

/** Wide enough to read on a large screen and to zoom once on a phone. */
const PAGE_WIDTH = 1240
const MAX_HEIGHT = 4096

/** The page as a PNG data URL, which the page's img-src 'self' data: CSP allows. */
export async function drawPdfPage(bytes: Uint8Array, pageNumber: number): Promise<string> {
  GlobalWorkerOptions.workerPort ??= new PdfWorker()
  const assets = `${import.meta.env.BASE_URL}${__PDFJS_ASSETS__}/`
  const task = getDocument({
    data: bytes,
    cMapUrl: `${assets}cmaps/`,
    standardFontDataUrl: `${assets}standard_fonts/`,
    wasmUrl: `${assets}wasm/`,
    // The platform CSP allows neither WebAssembly nor fonts from memory: decode images in plain
    // JavaScript and draw every glyph as a shape.
    useWasm: false,
    disableFontFace: true,
  })
  try {
    const page = await (await task.promise).getPage(pageNumber)
    const natural = page.getViewport({ scale: 1 })
    const scale = Math.min(PAGE_WIDTH / natural.width, MAX_HEIGHT / natural.height)
    const viewport = page.getViewport({ scale })
    const canvas = document.createElement('canvas')
    canvas.width = Math.ceil(viewport.width)
    canvas.height = Math.ceil(viewport.height)
    await page.render({ canvas, viewport }).promise
    return canvas.toDataURL('image/png')
  } finally {
    await task.destroy()
  }
}
