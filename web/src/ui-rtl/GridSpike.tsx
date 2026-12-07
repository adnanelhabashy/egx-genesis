import { createColumnHelper, createSortedRowModel, rowSortingFeature, tableFeatures, useTable } from '@tanstack/react-table'

/** One row of the sample EGX disclosure grid. */
type TradeRow = {
  company: string
  trades: number
  value: number
}

const tradeRows: TradeRow[] = [
  { company: 'الهرم للأوراق المالية', trades: 152, value: 3_250_000 },
  { company: 'الدلتا للاستثمار العقاري', trades: 98, value: 1_750_500 },
  { company: 'الوادي لصناعة السكر', trades: 210, value: 5_102_750 },
  { company: 'النيل للاتصالات', trades: 45, value: 890_000 },
]

const features = tableFeatures({ rowSortingFeature, sortedRowModel: createSortedRowModel() })
const columnHelper = createColumnHelper<typeof features, TradeRow>()
const columns = columnHelper.columns([
  columnHelper.accessor('company', { header: 'الشركة' }),
  columnHelper.accessor('trades', { header: 'عدد الصفقات' }),
  columnHelper.accessor('value', {
    header: ({ column }) => (
      <button type="button" data-testid="p9-sort-value" onClick={column.getToggleSortingHandler()}>
        القيمة (ج.م)
      </button>
    ),
  }),
])

function sortDirection(direction: 'asc' | 'desc' | false) {
  return direction === 'asc' ? 'ascending' : direction === 'desc' ? 'descending' : 'none'
}

/**
 * TanStack Table v9 grid with Arabic headers and data, sorted by clicking the
 * value column header (issue #50, ADR-0043). Grids are our own markup on the
 * headless table; grouping, aggregates and export stay server-side.
 */
export function GridSpike() {
  const table = useTable({ features, columns, data: tradeRows })
  return (
    <section aria-labelledby="p9-grid-heading">
      <h2 id="p9-grid-heading">TanStack Table — إفصاحات الشركات</h2>
      <table className="p9-grid" data-testid="p9-grid">
        <thead>
          {table.getHeaderGroups().map((group) => (
            <tr key={group.id}>
              {group.headers.map((header) => (
                <th
                  key={header.id}
                  scope="col"
                  data-testid={`p9-th-${header.column.id}`}
                  aria-sort={header.column.id === 'value'
                    ? sortDirection(header.column.getIsSorted())
                    : undefined}
                >
                  {header.isPlaceholder ? null : <table.FlexRender header={header} />}
                </th>
              ))}
            </tr>
          ))}
        </thead>
        <tbody>
          {table.getRowModel().rows.map((row) => (
            <tr key={row.id} data-testid="p9-grid-row">
              {row.getAllCells().map((cell) => (
                <td key={cell.id}>
                  <table.FlexRender cell={cell} />
                </td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </section>
  )
}
