// #378: the Form.io Data Grid renders a table with a drag-only reorder handle and no
// accessible row context. This subclass keeps the platform's supported component type
// `datagrid`, adds keyboard move-up/move-down controls, names every control and input by
// column and row in Arabic and English, and leaves the grid's own safe rendering intact.
import { Components, Formio } from '@formio/js/form'
import { t, type Locale } from '../i18n/strings'
import { datagridTitle, paletteText } from './paletteLocale'
import type { FormSchema } from './schema'

interface GridColumn {
  key?: string
  label?: string
  title?: string
  hideLabel?: boolean
}

interface GridComponent {
  component?: { disabled?: boolean; hidden?: boolean; validate?: { required?: boolean } }
  visible?: boolean
  getValue?: () => unknown
  setValue?: (value: unknown, flags?: Record<string, unknown>) => void
  redraw?: () => void
  element?: HTMLElement
}

interface DataGridBaseInstance {
  component: Record<string, unknown> & { disabled?: boolean; key?: string; validate?: Record<string, unknown> }
  options: { readOnly?: boolean; language?: string; lang?: string; design?: boolean }
  builderMode?: boolean
  disabled: boolean
  rows: Array<Record<string, GridComponent>>
  columns: GridColumn[]
  dataValue: Array<Record<string, unknown>>
  key: string
  attach(element: HTMLElement): Promise<unknown>
  setValue(value: unknown, flags?: Record<string, unknown>): boolean
  getColumns?(): GridColumn[]
  rebuild?(): Promise<unknown> | unknown
  redraw(): Promise<unknown>
  announce?(message: string): void
}

interface DataGridBaseConstructor {
  new (component: unknown, options: unknown, data: unknown): DataGridBaseInstance
  schema(...extend: unknown[]): Record<string, unknown>
}

const DataGridBase = Components.components.datagrid as unknown as DataGridBaseConstructor

type MoveDirection = 'up' | 'down'

class AccessibleDataGridComponent extends DataGridBase {
  static get builderInfo() {
    return {
      title: paletteText(datagridTitle),
      icon: 'th',
      group: 'data',
      weight: 30,
      showPreview: false,
      schema: AccessibleDataGridComponent.schema(),
    }
  }

  static schema(...extend: unknown[]): Record<string, unknown> {
    // An untouched optional Detail List starts empty instead of submitting `[{}]` (#378).
    return super.schema({ initEmpty: true, reorder: true }, ...extend)
  }

  private pendingFocus?: { rowIndex: number; action: MoveDirection }

  async attach(element: HTMLElement): Promise<unknown> {
    const attached = await super.attach(element)
    if (!this.builderMode && !this.options.design)
      this.decorate(element)
    return attached
  }

  private locale(): Locale {
    return (this.options.lang ?? this.options.language) === 'en' ? 'en' : 'ar'
  }

  private isReadOnly(): boolean {
    return this.options.readOnly === true || this.disabled === true || this.component.disabled === true
  }

  private decorate(element: HTMLElement): void {
    const locale = this.locale()
    const readOnly = this.isReadOnly()
    const table = element.querySelector('table.datagrid-table') as HTMLElement | null
    if (!table) return
    const headers = Array.from(table.querySelectorAll('thead th')) as HTMLElement[]
    for (const header of headers) {
      header.setAttribute('scope', 'col')
      const hidden = header.querySelector('span.visually-hidden')
      const text = hidden?.textContent?.trim()
      if (hidden && (text === 'Add/Remove' || text === 'addOrRemove'))
        hidden.textContent = t(locale, 'grid.addOrRemove')
    }
    if (readOnly)
      table.querySelectorAll('button.formio-button-add-row, button.formio-button-remove-row')
        .forEach((button) => button.remove())

    const bodyRows = (Array.from(table.querySelectorAll('tbody tr')) as HTMLElement[])
      .filter((row) => !row.classList.contains('datagrid-group-header'))
    const columns = (this.getColumns?.() ?? this.columns ?? [])
    const dataStart = this.component.reorder === true ? 1 : 0

    bodyRows.forEach((row, index) => {
      const rowNumber = index + 1
      row.dataset.egxRow = String(rowNumber)
      for (let columnIndex = 0; columnIndex < columns.length; columnIndex++) {
        const cell = row.children[dataStart + columnIndex] as HTMLElement | undefined
        if (!cell) continue
        const column = columns[columnIndex]
        const columnLabel = column.hideLabel
          ? column.key ?? ''
          : column.label || column.title || column.key || ''
        for (const input of Array.from(cell.querySelectorAll('input, select, textarea')) as HTMLElement[]) {
          const ownLabel = (input.getAttribute('aria-label')
            || (input as HTMLInputElement).labels?.[0]?.textContent
            || '').replace(/\s+/g, ' ').trim()
          const componentClass = input.closest('[class*="formio-component-"]')?.className ?? ''
          const part = /\bformio-component-day\b/.test(componentClass)
            ? (ownLabel.toLowerCase() === 'autocomplete' ? '' : ownLabel)
            : /\bformio-component-localisedText\b|\bformio-component-radio\b/.test(componentClass) ? ownLabel : ''
          const base = part ? `${columnLabel} ${part}` : columnLabel
          input.setAttribute('aria-label',
            t(locale, 'grid.cell').replace('{label}', base).replace('{row}', String(rowNumber)))
          input.removeAttribute('aria-labelledby')
        }
      }
      row.querySelectorAll('button.formio-drag-button').forEach((button) => {
        button.setAttribute('aria-label', t(locale, 'grid.dragRow').replace('{row}', String(rowNumber)))
        button.setAttribute('tabindex', '-1')
      })
      row.querySelectorAll('button.formio-button-remove-row').forEach((button) => {
        button.setAttribute('aria-label', t(locale, 'grid.removeRow').replace('{row}', String(rowNumber)))
      })
    })

    const addLabel = t(locale, 'grid.addRow').replace('{row}', String(this.dataValue.length + 1))
    element.querySelectorAll('button.formio-button-add-row').forEach((button) => {
      button.setAttribute('aria-label', addLabel)
      // The visible label is the same safe localized text so the accessible name
      // contains the button's visible content (WCAG 2.5.3) and never Creator HTML.
      button.textContent = addLabel
    })

    if (!readOnly && !table.querySelector('th[data-egx-row-actions]')) {
      const headerRow = table.querySelector('thead tr')
      if (headerRow) {
        const header = document.createElement('th')
        header.setAttribute('scope', 'col')
        header.dataset.egxRowActions = ''
        const hidden = document.createElement('span')
        hidden.className = 'visually-hidden'
        hidden.textContent = t(locale, 'grid.rowActions')
        header.append(hidden)
        headerRow.append(header)
      }
      bodyRows.forEach((row, index) => {
        const cell = document.createElement('td')
        cell.className = 'egx-grid-row-actions'
        cell.dataset.egxRowActions = ''
        cell.append(
          this.moveButton('up', index, bodyRows.length, locale),
          this.moveButton('down', index, bodyRows.length, locale),
        )
        row.append(cell)
      })
    }

    if (this.pendingFocus) {
      const pending = this.pendingFocus
      this.pendingFocus = undefined
      const row = bodyRows[pending.rowIndex]
      const button = row?.querySelector(`button[data-egx-move="${pending.action}"]`) as HTMLButtonElement | null
      if (button && !button.disabled) button.focus()
      else {
        const input = row?.querySelector('input:not([type="hidden"]), select, textarea') as HTMLElement | null
        if (input) input.focus()
        else (element.querySelector('button.formio-button-add-row') as HTMLElement | null)?.focus()
      }
    }
  }

  private moveButton(direction: MoveDirection, index: number, total: number, locale: Locale): HTMLButtonElement {
    const button = document.createElement('button')
    button.type = 'button'
    button.className = `btn btn-sm btn-outline-secondary egx-grid-move-${direction}`
    button.dataset.egxMove = direction
    button.disabled = direction === 'up' ? index === 0 : index === total - 1
    button.setAttribute('aria-label',
      t(locale, direction === 'up' ? 'grid.moveUp' : 'grid.moveDown').replace('{row}', String(index + 1)))
    const icon = document.createElement('span')
    icon.setAttribute('aria-hidden', 'true')
    icon.textContent = direction === 'up' ? '↑' : '↓'
    button.append(icon)
    button.addEventListener('click', (event) => {
      event.preventDefault()
      event.stopPropagation()
      this.moveRow(index, direction === 'up' ? -1 : 1)
    })
    return button
  }

  private moveRow(index: number, delta: number): void {
    const target = index + delta
    if (target < 0 || target >= this.dataValue.length) return
    const reordered = this.dataValue.map((row) => ({ ...row }))
    const [moved] = reordered.splice(index, 1)
    reordered.splice(target, 0, moved)
    this.pendingFocus = { rowIndex: target, action: delta < 0 ? 'up' : 'down' }
    this.setValue(reordered, { isReordered: true, modified: true })
    const rebuilt = this.rebuild?.()
    if (rebuilt && typeof (rebuilt as Promise<unknown>).then === 'function')
      void (rebuilt as Promise<unknown>)
    else
      void this.redraw()
    this.announce?.(t(this.locale(), 'grid.rowMoved').replace('{row}', String(target + 1)))
  }
}

/** Registers the accessible Data Grid component (Runtime and Studio). */
export function registerAccessibleGridComponent(): void {
  const plugin = { components: { datagrid: AccessibleDataGridComponent } }
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use(plugin)
}


/** Existing Forms may predate the grid default: an optional Detail List starts with no
 * rows so an untouched grid never submits `[{}]`; a schema that sets `initEmpty` explicitly
 * keeps its setting. */
export function normalizeGridSchema(schema: FormSchema): FormSchema {
  let changed = false
  const walk = (node: unknown): unknown => {
    if (Array.isArray(node)) return node.map((item) => walk(item))
    if (typeof node !== 'object' || node === null) return node
    const copy: Record<string, unknown> = { ...(node as Record<string, unknown>) }
    if (copy.type === 'datagrid' && copy.initEmpty === undefined) {
      copy.initEmpty = true
      changed = true
    }
    for (const key of ['components', 'columns']) {
      if (!(key in copy)) continue
      const next = walk(copy[key])
      if (next !== copy[key]) {
        copy[key] = next
        changed = true
      }
    }
    return copy
  }
  const components = walk(schema.components)
  return changed ? { ...schema, components: Array.isArray(components) ? components : [] } : schema
}
