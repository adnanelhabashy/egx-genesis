import './telerik-jquery'
import '@progress/telerik-jquery-report-viewer/dist/js/telerikReportViewer.kendo.min.js'
import '@progress/telerik-jquery-report-viewer/dist/js/telerikReportViewer.min.js'
import '@progress/telerik-jquery-report-viewer/dist/styles/telerikReportViewer.min.css'
import { TelerikReportViewer } from '@progress/telerik-react-report-viewer'

const arabicResources: Record<string, string> = {
  loadingReport: 'جارٍ تحميل التقرير…',
  loadingParameters: 'جارٍ تحميل المعاملات…',
  preparingDownload: 'جارٍ تجهيز المستند للتنزيل…',
  preparingPrint: 'جارٍ تجهيز المستند للطباعة…',
  errorUnauthorizedOrForbidden: 'ليس لديك صلاحية لعرض هذا التقرير.',
  errorServiceUrl: 'تعذّر الاتصال بخدمة التقارير.',
  noPageToDisplay: 'لا توجد صفحة لعرضها.',
}

export default function TelerikViewer({ serviceUrl, reportKey, lang, csrf, parameters, onError }: {
  serviceUrl: string
  reportKey: string
  lang: 'ar' | 'en'
  csrf: string
  parameters: Record<string, string>
  onError?: (status: number) => void
}) {
  return (
    <div dir={lang === 'ar' ? 'rtl' : 'ltr'} className={lang === 'ar' ? 'k-rtl' : undefined}>
      <TelerikReportViewer
        serviceUrl={serviceUrl}
        templateUrl="/vendor/telerikReportViewerTemplate.html"
        reportSource={{ report: reportKey, parameters }}
        viewMode="INTERACTIVE"
        pageMode="CONTINUOUS_SCROLL"
        scaleMode="FIT_PAGE_WIDTH"
        scale={1}
        enableAccessibility
        localizationResources={lang === 'ar' ? arabicResources : undefined}
        httpHeaders={{ headers: { 'X-CSRF-Token': csrf } }}
        viewerContainerStyle={{ height: '70vh', minHeight: 420, width: '100%' }}
        error={(_e, args) => {
          if (args?.error?.includes('401') || args?.error?.includes('403')) onError?.(403)
          else onError?.(500)
        }}
      />
    </div>
  )
}
