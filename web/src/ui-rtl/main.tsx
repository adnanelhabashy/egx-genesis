import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '@fontsource/noto-sans-arabic/arabic-400.css'
import '@fontsource/noto-sans-arabic/latin-400.css'
import './uiArea.css'

const root = document.querySelector('#p9-ui-surface')
if (root) {
  createRoot(root).render(
    <StrictMode>
      <div className="ui-area" dir="rtl" lang="ar">
        <h1>بوابة الإفصاحات — مكتبات الواجهة في العربية</h1>
      </div>
    </StrictMode>,
  )
}
