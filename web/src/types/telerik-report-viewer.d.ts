declare module 'jquery' {
  const jQuery: (selector?: unknown) => unknown
  export default jQuery
}

declare module '@progress/telerik-jquery-report-viewer/dist/js/telerikReportViewer.kendo.min.js'
declare module '@progress/telerik-jquery-report-viewer/dist/js/telerikReportViewer.min.js'

declare module '@progress/telerik-react-report-viewer' {
  import type { Component } from 'react'

  export interface TelerikReportViewerProps {
    id?: string
    serviceUrl: string
    templateUrl?: string
    reportSource?: { report: string; parameters?: Record<string, string> }
    parameters?: Record<string, unknown>
    httpHeaders?: { headers: Record<string, string> }
    viewMode?: 'INTERACTIVE' | 'PRINT_PREVIEW'
    pageMode?: 'SINGLE_PAGE' | 'CONTINUOUS_SCROLL'
    scaleMode?: 'SPECIFIC' | 'FIT_PAGE_WIDTH'
    scale?: number
    enableAccessibility?: boolean
    parametersAreaVisible?: boolean
    localizationResources?: Record<string, string>
    viewerContainerStyle?: Record<string, string | number>
    ready?: (e: unknown, args: unknown) => void
    error?: (e: unknown, args: { error?: string }) => void
  }

  export class TelerikReportViewer extends Component<TelerikReportViewerProps> {
    refreshReport(): void
    setReportSource(source: { report: string; parameters?: Record<string, string> }): void
    dispose(): void
  }
}
