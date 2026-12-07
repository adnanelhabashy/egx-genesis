import * as echarts from 'echarts'
import arLocale from 'echarts/i18n/langAR-obj.js'
import { useEffect, useRef } from 'react'
import { spikeHandle } from './handle.ts'

echarts.registerLocale('AR', arLocale)

const monthCategories = ['يناير', 'فبراير', 'مارس', 'أبريل', 'مايو', 'يونيو']
const yAxisPosition = 'right' as const

const chartOption: echarts.EChartsOption = {
  textStyle: { fontFamily: "'Geeza Pro', 'Segoe UI', system-ui, sans-serif" },
  tooltip: { trigger: 'axis' },
  // RTL layout: the value axis sits on the right edge, matching Arabic
  // reading order (ADR-0043 "ECharts with Arabic locale").
  yAxis: { position: yAxisPosition, name: 'مليون ج.م' },
  xAxis: { type: 'category', inverse: true, data: monthCategories },
  series: [
    {
      name: 'حجم التداول',
      type: 'bar',
      data: [4.2, 5.8, 3.9, 6.4, 7.1, 5.5],
    },
  ],
}

/**
 * ECharts bar chart in Arabic: AR locale registered, Arabic month categories,
 * y-axis on the right for RTL (issue #50, ADR-0043).
 */
export function ChartSpike() {
  const container = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    if (!container.current) return
    const chart = echarts.init(container.current, 'AR', { renderer: 'canvas' })
    chart.setOption(chartOption)
    spikeHandle.chart = {
      locale: 'AR',
      categories: monthCategories,
      yAxisPosition,
      xAxisInverse: true,
    }
    return () => chart.dispose()
  }, [])

  return (
    <section aria-labelledby="p9-chart-heading">
      <h2 id="p9-chart-heading">ECharts — حجم التداول الشهري</h2>
      <div className="p9-chart" ref={container} data-testid="p9-chart" role="img" aria-label="حجم التداول الشهري في البورصة المصرية" />
    </section>
  )
}
