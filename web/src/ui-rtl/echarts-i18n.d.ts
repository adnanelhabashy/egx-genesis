// echarts ships its locale objects as CommonJS files without type
// declarations; this ambient declaration types the one we register.
declare module 'echarts/i18n/langAR-obj.js' {
  import type { LocaleOption } from 'echarts'
  const locale: LocaleOption
  export default locale
}
