import * as echarts from 'echarts'
import arLocale from 'echarts/i18n/langAR-obj.js'
import { useEffect, useRef } from 'react'
import { spikeHandle } from './handle.ts'

echarts.registerLocale('AR', arLocale)

const monthCategories = ['يناير', 'فبراير', 'مارس', 'أبريل', 'مايو', 'يونيو']
const yAxisPosition = 'right' as const

const chartOption: echarts.EChartsOption = {
  textStyle: { fontFamily: "'Noto Sans Arabic', sans-serif" },
  aria: {
    enabled: true,
    // ECharts uses the first dimension as the category name. Announce only
    // the trading volume as the value.
    label: { data: { excludeDimensionId: [0] } },
  },
  animation: false,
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
    const element = container.current
    if (!element) return

    let chart: echarts.ECharts | undefined
    let disposed = false
    void document.fonts.load('400 16px "Noto Sans Arabic"', monthCategories[0]).then(() => {
      if (disposed) return
      const instance = echarts.init(element, undefined, { renderer: 'canvas', locale: 'AR' })
      chart = instance
      instance.setOption(chartOption)
      spikeHandle.readChart = () => {
        const options = instance.getOption() as { xAxis: [{ data: string[] }]; yAxis: [{ position: string }] }
        const categories = options.xAxis[0].data
        const firstX = instance.convertToPixel({ xAxisIndex: 0 }, categories[0])
        const lastX = instance.convertToPixel({ xAxisIndex: 0 }, categories[categories.length - 1])
        return {
          firstCategory: categories[0],
          yAxisPosition: options.yAxis[0].position,
          firstCategoryIsRightmost: firstX > lastX,
        }
      }
    })
    return () => {
      disposed = true
      spikeHandle.readChart = null
      chart?.dispose()
    }
  }, [])

  return (
    <section aria-labelledby="p9-chart-heading">
      <h2 id="p9-chart-heading">ECharts — حجم التداول الشهري</h2>
      <div className="p9-chart" ref={container} data-testid="p9-chart" />
    </section>
  )
}
