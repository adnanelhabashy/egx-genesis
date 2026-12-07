import { Puck, type Config, type Data } from '@puckeditor/core'
import { useEffect, useState } from 'react'

type KpiCardProps = {
  'العنوان': string
  'القيمة': string
}

const puckConfig: Config<{ KpiCard: KpiCardProps }> = {
  root: {
    render: ({ children }) => (
      <div className="p9-canvas" dir="rtl" lang="ar" data-testid="p9-puck-canvas">{children}</div>
    ),
  },
  components: {
    KpiCard: {
      fields: {
        العنوان: { type: 'text' },
        القيمة: { type: 'text' },
      },
      defaultProps: {
        'العنوان': 'صافي الأرباح',
        'القيمة': '١٢٣ مليون ج.م',
      },
      render: ({ العنوان, القيمة }) => (
        <div className="p9-kpi" data-testid="p9-kpi-card">
          <div className="p9-kpi-title">{العنوان}</div>
          <div className="p9-kpi-value">{القيمة}</div>
        </div>
      ),
    },
  },
}

const initialData: Data = {
  content: [],
  root: {},
}

/**
 * Puck page editor inside the RTL area (issue #50, ADR-0043). Puck itself has
 * no RTL mode in 0.24.2 — this spike records how it behaves inside a
 * dir="rtl" container. Field keys are Arabic so the edit panel proves Arabic
 * labels; saved pages will live in our own Page schema regardless.
 */
export function PuckSpike() {
  const [data, setData] = useState<Data>(initialData)

  useEffect(() => {
    window.__uiRtlSpike.puckData = data
  }, [data])
  return (
    <section aria-labelledby="p9-puck-heading">
      <h2 id="p9-puck-heading">Puck — محرر الصفحات</h2>
      <div className="p9-puck" data-testid="p9-puck">
        <Puck config={puckConfig} data={data} onChange={setData} onPublish={() => undefined} />
      </div>
    </section>
  )
}
