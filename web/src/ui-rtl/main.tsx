import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '@puckeditor/core/no-external.css'
import './uiArea.css'
import { ChartSpike } from './ChartSpike.tsx'
import { GridSpike } from './GridSpike.tsx'
import { PuckSpike } from './PuckSpike.tsx'

const root = document.querySelector('#p9-ui-surface')
if (root) {
  createRoot(root).render(
    <StrictMode>
      <div className="ui-area" dir="rtl" lang="ar">
        <h1>بوابة الإفصاحات — مكتبات الواجهة في العربية</h1>
        <GridSpike />
        <ChartSpike />
        <PuckSpike />
      </div>
    </StrictMode>,
  )
}
