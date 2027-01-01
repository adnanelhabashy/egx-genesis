// The Studio's visual Rule editor (ADR-0007, issue #71). Creators choose fields,
// operators and values; the editor writes the typed Rule JSON. Nobody types an
// expression. Every Rule carries test cases whose expected values are computed by the
// browser evaluator on each change; Publish re-runs them through the .NET evaluator and
// blocks the Release on disagreement.
import { useMemo, useState } from 'react'
import { AlertTriangleIcon, CheckCircle2Icon, PlayIcon, PlusIcon, SparklesIcon, Trash2Icon } from 'lucide-react'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { EmptyState } from '../ui/components/page-header'
import { StatusBadge } from '../ui/components/status-badge'

const controlClass = 'h-9 rounded-lg border border-[var(--control-border)] bg-background px-2.5 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:opacity-50'
const fieldLabelClass = 'inline-flex flex-col gap-1.5 text-xs font-medium text-muted-foreground'
const groupClass = 'space-y-3 rounded-xl border border-border bg-muted/20 p-4'
import {
  RULE_KINDS,
  runRuleTest,
  validateRules,
  withFreshExpectations,
  type RuleDefinition,
  type RuleKind,
  type RuleTestCase,
} from '../rules/definition'
import {
  AGGREGATE_OPS,
  CALCULATION_OPS,
  COMPARISON_OPS,
  calculationToExpression,
  condition,
  conditionToExpression,
  expressionToCalculation,
  expressionToCondition,
  expressionToRowsCalculation,
  group,
  rowsCalculationToExpression,
  type AggregateOp,
  type CalculationOp,
  type ConditionNode,
  type RuleCondition,
  type RowsCalculation,
  type RuleCalculation,
} from '../rules/condition'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import type { FormFieldInfo } from '../forms/schema'
import { NUMERIC_COMPONENT_TYPES, tagFieldValue } from '../rules/formData'
import type { TaggedValue } from '../rules/rule-format'

const comparisonKeys: Record<string, StringKey> = {
  eq: 'rules.op.eq', ne: 'rules.op.ne', lt: 'rules.op.lt', lte: 'rules.op.lte',
  gt: 'rules.op.gt', gte: 'rules.op.gte', in: 'rules.op.in', is_null: 'rules.op.is_null',
  not_null: 'rules.op.not_null', empty: 'rules.op.empty',
}

const calculationKeys: Record<string, StringKey> = {
  add: 'rules.op.add', sub: 'rules.op.sub', mul: 'rules.op.mul', div: 'rules.op.div',
}

const aggregateKeys: Record<AggregateOp, StringKey> = {
  sum: 'rules.op.sum', count: 'rules.op.count', min: 'rules.op.min', max: 'rules.op.max',
}

const kindKeys: Record<RuleKind, StringKey> = {
  visibility: 'rules.kind.visibility',
  required: 'rules.kind.required',
  calculation: 'rules.kind.calculation',
}

export interface RuleEditorProps {
  rules: RuleDefinition[]
  fields: FormFieldInfo[]
  onChange: (rules: RuleDefinition[]) => void
}

export default function RuleEditor({ rules, fields, onChange }: RuleEditorProps) {
  const { t } = useLocale()
  const errors = useMemo(() => validateRules(rules, fields), [rules, fields])

  const replace = (index: number, next: RuleDefinition) =>
    onChange(rules.map((rule, position) => (position === index ? withFreshExpectations(next) : rule)))
  const remove = (index: number) => onChange(rules.filter((_, position) => position !== index))
  const add = () => {
    if (fields.length === 0) return
    onChange([...rules, newRule(rules, fields)])
  }

  return (
    <section className="mt-8 space-y-5 border-t border-border pt-6" aria-labelledby="egx-rules-title">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div className="space-y-1">
          <h2 id="egx-rules-title" className="text-lg font-semibold tracking-tight">{t('rules.title')}</h2>
          <p className="max-w-2xl text-sm text-muted-foreground">{t('rules.description')}</p>
        </div>
        <Button type="button" variant="outline" size="sm" onClick={add} disabled={fields.length === 0}>
          <PlusIcon className="size-4" aria-hidden="true" />
          <span>{t('rules.add')}</span>
        </Button>
      </div>
      {rules.length === 0 && (
        <EmptyState
          icon={<SparklesIcon className="size-5" aria-hidden="true" />}
          title={t('rules.empty')}
          description={fields.length === 0 ? t('rules.addFieldFirst') : undefined}
        />
      )}
      {rules.map((rule, index) => (
        <RuleCard
          key={index}
          rule={rule}
          fields={fields}
          errors={errors.get(rule.key) ?? []}
          onChange={(next) => replace(index, next)}
          onRemove={() => remove(index)}
        />
      ))}
    </section>
  )
}

interface RuleCardProps {
  rule: RuleDefinition
  fields: FormFieldInfo[]
  errors: string[]
  onChange: (rule: RuleDefinition) => void
  onRemove: () => void
}

function RuleCard({ rule, fields, errors, onChange, onRemove }: RuleCardProps) {
  const { t } = useLocale()
  const changeKind = (kind: RuleKind) => {
    if (kind === rule.kind) return
    const first = fields[0]
    if (!first) return
    const expression = kind === 'calculation'
      ? defaultCalculationExpression(fields)
      : conditionToExpression(group('and', [defaultCondition(fields)]))
    const numeric = fields.find((field) => field.parent === undefined && NUMERIC_COMPONENT_TYPES[field.type])
    const target = kind === 'calculation'
      ? numeric?.key ?? first.key
      : fields.find((field) => field.key === rule.target)?.key ?? fields[1]?.key ?? first.key
    onChange({ ...rule, kind, target, expression })
  }

  return (
    <Card role="region" aria-label={`${t('rules.ruleAria')} ${rule.key}`}>
      <CardHeader className="flex flex-row flex-wrap items-end gap-3">
        <CardTitle className="sr-only">{t('rules.ruleAria')} {rule.key}</CardTitle>
        <label className={fieldLabelClass}>
          {t('rules.key')}
          <input className={controlClass} value={rule.key} onChange={(event) => onChange({ ...rule, key: event.target.value })} />
        </label>
        <label className={fieldLabelClass}>
          {t('rules.name')}
          <input className={controlClass} value={rule.name ?? ''} onChange={(event) => onChange({ ...rule, name: event.target.value })} />
        </label>
        <label className={fieldLabelClass}>
          {t('rules.kind')}
          <select className={controlClass} value={rule.kind} onChange={(event) => changeKind(event.target.value as RuleKind)}>
            {Object.keys(RULE_KINDS).map((kind) => (
              <option key={kind} value={kind}>{t(kindKeys[kind as RuleKind])}</option>
            ))}
          </select>
        </label>
        <label className={fieldLabelClass}>
          {t('rules.field')}
          <select className={controlClass} value={rule.target} onChange={(event) => onChange({ ...rule, target: event.target.value })}>
            {(rule.kind === 'calculation'
              ? fields.filter((field) => field.parent === undefined && NUMERIC_COMPONENT_TYPES[field.type])
              : fields).map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
          </select>
        </label>
        <Button type="button" variant="destructive" size="sm" onClick={onRemove}>
          <Trash2Icon className="size-4" aria-hidden="true" />
          <span>{t('rules.remove')}</span>
        </Button>
      </CardHeader>
      <CardContent className="space-y-4">
        {errors.length > 0 && (
          <Alert variant="destructive">
            <AlertDescription>
              <ul className="list-disc space-y-1 ps-5">
                {errors.map((error) => <li key={error}>{error}</li>)}
              </ul>
            </AlertDescription>
          </Alert>
        )}

        {rule.kind === 'calculation'
          ? <CalculationEditor rule={rule} fields={fields} onChange={onChange} />
          : <ConditionRuleEditor rule={rule} fields={fields} onChange={onChange} />}

        <TestCases rule={rule} fields={fields} onChange={onChange} />
      </CardContent>
    </Card>
  )
}

function ConditionRuleEditor({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
  const parsed = expressionToCondition(rule.expression)
  if (!parsed) return <AdvancedExpression rule={rule} fields={fields} onChange={onChange} />
  const node = parsed.kind === 'group' ? parsed : group('and', [parsed])
  return (
    <ConditionEditor
      node={node}
      fields={fields}
      onChange={(next) => onChange({ ...rule, expression: conditionToExpression(next) })}
    />
  )
}

function ConditionEditor({ node, fields, onChange, onRemove }: {
  node: ConditionNode
  fields: FormFieldInfo[]
  onChange: (node: ConditionNode) => void
  onRemove?: () => void
}) {
  if (node.kind === 'group') {
    const replaceChild = (index: number, child: ConditionNode) =>
      onChange({ ...node, children: node.children.map((current, position) => (position === index ? child : current)) })
    const removeChild = (index: number) => {
      if (node.children.length <= 1) return
      onChange({ ...node, children: node.children.filter((_, position) => position !== index) })
    }
    return (
      <fieldset className={groupClass}>
        <legend className="px-1 text-sm font-semibold">Condition</legend>
        <label className={fieldLabelClass}>
          {'Match '}
          <select className={controlClass} value={node.op} onChange={(event) => onChange({ ...node, op: event.target.value as 'and' | 'or' })}>
            <option value="and">all of</option>
            <option value="or">any of</option>
          </select>
        </label>
        {node.children.map((child, index) => (
          <ConditionEditor
            key={index}
            node={child}
            fields={fields}
            onChange={(next) => replaceChild(index, next)}
            onRemove={() => removeChild(index)}
          />
        ))}
        <div className="flex flex-wrap items-center gap-2">
          <Button size="sm" variant="outline" type="button" onClick={() => onChange({ ...node, children: [...node.children, defaultCondition(fields)] })}>
            Add condition
          </Button>
          <Button size="sm" variant="outline" type="button" onClick={() => onChange({
            ...node,
            children: [...node.children, { kind: 'group', op: 'and', children: [defaultCondition(fields)] }],
          })}>
            Add group
          </Button>
          {onRemove && <Button size="sm" variant="ghost" type="button" onClick={onRemove}>Remove group</Button>}
        </div>
      </fieldset>
    )
  }
  return <ConditionLeaf node={node} fields={fields} onChange={onChange} onRemove={onRemove} />
}

function ConditionLeaf({ node, fields, onChange, onRemove }: {
  node: RuleCondition
  fields: FormFieldInfo[]
  onChange: (node: RuleCondition) => void
  onRemove?: () => void
}) {
  const { t } = useLocale()
  const field = fields.find((candidate) => candidate.key === node.field) ?? fields[0]
  const needsValue = node.op !== 'is_null' && node.op !== 'not_null' && node.op !== 'empty'
  return (
    <div className="flex flex-wrap items-end gap-3 rounded-md bg-muted/50 p-3">
      <label className={fieldLabelClass}>
        {t('rules.field')}
        <select
          className={controlClass}
          aria-label={t('rules.conditionField')}
          value={node.field}
          onChange={(event) => {
            const nextField = fields.find((candidate) => candidate.key === event.target.value)
            onChange(condition(event.target.value, node.op, nextField ? literalForOp(nextField, node.op) : undefined))
          }}
        >
          {fields.map((candidate) => <option key={candidate.key} value={candidate.key}>{candidate.label} ({candidate.key})</option>)}
        </select>
      </label>
      <label className={fieldLabelClass}>
        {t('rules.conditionOperatorLabel')}
        <select
          className={controlClass}
          aria-label={t('rules.conditionOperator')}
          value={node.op}
          onChange={(event) => {
            const op = event.target.value as RuleCondition['op']
            const needs = op !== 'is_null' && op !== 'not_null' && op !== 'empty'
            onChange(condition(node.field, op, needs ? field ? literalForOp(field, op, node.value) : { t: 'null' } : undefined))
          }}
        >
          {Object.keys(COMPARISON_OPS).map((op) => (
            <option key={op} value={op}>{t(comparisonKeys[op])}</option>
          ))}
        </select>
      </label>
      {needsValue && field && (
        <LiteralEditor
          field={field}
          op={node.op}
          value={node.value}
          onChange={(value) => onChange(condition(node.field, node.op, value))}
        />
      )}
      {onRemove && <Button size="sm" variant="ghost" type="button" onClick={onRemove}>{t('rules.removeShort')}</Button>}
    </div>
  )
}

function LiteralEditor({ field, op, value, onChange }: {
  field: FormFieldInfo
  op: RuleCondition['op']
  value: TaggedValue | undefined
  onChange: (value: TaggedValue) => void
}) {
  const { t } = useLocale()
  if (op === 'in') return <ListInput field={field} value={value} onChange={onChange} />
  if (NUMERIC_COMPONENT_TYPES[field.type]) {
    return (
      <DecimalInput
        label={`${t('rules.value')} `}
        ariaLabel={t('rules.conditionValue')}
        value={value}
        onChange={(text) => {
          if (text.length === 0) onChange({ t: 'null' })
          else {
            try {
              onChange(tagFieldValue({ key: '', type: field.type }, text))
            } catch {
              // keep the partially typed text; the parent updates once it is a valid decimal
            }
          }
        }}
      />
    )
  }
  if (field.type === 'checkbox') {
    return (
      <label className={fieldLabelClass}>
        {t('rules.value')}{' '}
        <select className={controlClass}
          aria-label={t('rules.conditionValue')}
          value={value?.t === 'bool' && value.v ? 'true' : 'false'}
          onChange={(event) => onChange({ t: 'bool', v: event.target.value === 'true' })}
        >
          <option value="true">{t('rules.checked')}</option>
          <option value="false">{t('rules.unchecked')}</option>
        </select>
      </label>
    )
  }
  if (field.type === 'selectboxes') {
    const selected = value?.t === 'list'
      ? value.v.map((item) => item.t === 'string' ? item.v : '').filter((item) => item.length > 0).join(', ')
      : ''
    return (
      <label className={fieldLabelClass}>
        {t('rules.valuesCsv')}{' '}
        <input className={controlClass}
          aria-label={t('rules.conditionValue')}
          value={selected}
          onChange={(event) => onChange({
            t: 'list',
            v: event.target.value.split(',').map((item) => item.trim()).filter((item) => item.length > 0)
              .map((item) => ({ t: 'string', v: item })),
          })}
        />
      </label>
    )
  }
  return (
    <label className={fieldLabelClass}>
      {t('rules.value')}{' '}
      <input className={controlClass}
        aria-label={t('rules.conditionValue')}
        value={value?.t === 'string' ? value.v : ''}
        onChange={(event) => onChange({ t: 'string', v: event.target.value })}
      />
    </label>
  )
}

function ListInput({ field, value, onChange }: {
  field: FormFieldInfo
  value: TaggedValue | undefined
  onChange: (value: TaggedValue) => void
}) {
  const external = value?.t === 'list'
    ? value.v.map((item) => item.t === 'string' || item.t === 'decimal' ? item.v : item.t === 'bool' ? String(item.v) : '').join(', ')
    : ''
  const { t } = useLocale()
  const [text, setText] = useState(external)
  const [seen, setSeen] = useState(external)
  if (external !== seen) {
    setSeen(external)
    setText(external)
  }
  return (
    <label className={fieldLabelClass}>
      {t('rules.valuesCsv')}{' '}
      <input className={controlClass}
        aria-label={t('rules.conditionValues')}
        value={text}
        onChange={(event) => {
          setText(event.target.value)
          const parts = event.target.value.split(',').map((item) => item.trim()).filter((item) => item.length > 0)
          try {
            const items = parts.map((part): TaggedValue => {
              if (field.type === 'checkbox') return { t: 'bool', v: part === 'true' }
              if (field.type === 'selectboxes') return { t: 'string', v: part }
              return tagFieldValue(field, part)
            })
            onChange({ t: 'list', v: items })
          } catch {
            // keep the partially typed list; the parent updates once every item is valid
          }
        }}
      />
    </label>
  )
}

function CalculationEditor({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
  const { t } = useLocale()
  const overRows = expressionToRowsCalculation(rule.expression)
  const overFields = expressionToCalculation(rule.expression)
  if (!overRows && !overFields) return <AdvancedExpression rule={rule} fields={fields} onChange={onChange} />
  if (numericHeaderFields(fields).length === 0) return <p>{t('rules.calculationNeedsNumber')}</p>

  const updateRows = (next: RowsCalculation) => onChange({ ...rule, expression: rowsCalculationToExpression(next) })
  const updateFields = (next: RuleCalculation) => onChange({ ...rule, expression: calculationToExpression(next) })
  const hasList = fields.some((field) => field.type === 'datagrid')
  return (
    <fieldset className={groupClass}>
      <legend>{t('rules.calculation')}</legend>
      <div className="flex flex-wrap items-end gap-3">
        {(hasList || overRows) && (
          <label className={fieldLabelClass}>
            {t('rules.calcSource')}{' '}
            <select className={controlClass}
              aria-label={t('rules.calcSource')}
              value={overRows ? 'rows' : 'fields'}
              onChange={(event) => {
                if (event.target.value === 'rows') updateRows(defaultRowsCalculation(fields))
                else updateFields(defaultCalculation(fields))
              }}
            >
              <option value="fields">{t('rules.calcSourceFields')}</option>
              <option value="rows">{t('rules.calcSourceRows')}</option>
            </select>
          </label>
        )}
        {overRows && <RowsCalculationFields value={overRows} fields={fields} onChange={updateRows} />}
        {overFields && <FieldsCalculationFields value={overFields} fields={fields} onChange={updateFields} />}
      </div>
    </fieldset>
  )
}

/** What an aggregate can read: a number column, or for `count` also the list's rows. */
function rowsCalculationSources(op: AggregateOp, fields: FormFieldInfo[]): FormFieldInfo[] {
  return fields.filter((field) => field.parent === undefined
    ? op === 'count' && field.type === 'datagrid'
    : NUMERIC_COMPONENT_TYPES[field.type])
}

function RowsCalculationFields({ value, fields, onChange }: {
  value: RowsCalculation
  fields: FormFieldInfo[]
  onChange: (value: RowsCalculation) => void
}) {
  const { t } = useLocale()
  const sources = rowsCalculationSources(value.op, fields)
  const sourceLabel = (field: FormFieldInfo) => {
    const list = fields.find((candidate) => candidate.key === field.parent)
    return list ? `${list.label}: ${field.label} (${field.key})` : `${field.label}: ${t('rules.calcAllRows')} (${field.key})`
  }
  const changeOp = (op: AggregateOp) => {
    const next = rowsCalculationSources(op, fields)
    const list = value.field.split('.')[0]
    const source = next.find((field) => field.key === value.field) ?? next.find((field) => field.parent === list) ?? next[0]
    onChange({ op, field: source?.key ?? value.field })
  }
  return (
    <>
      <label className={fieldLabelClass}>
        {t('rules.conditionOperatorLabel')}{' '}
        <select className={controlClass}
          aria-label={t('rules.calcRowsOperator')}
          value={value.op}
          onChange={(event) => changeOp(event.target.value as AggregateOp)}
        >
          {AGGREGATE_OPS.map((op) => (
            <option key={op} value={op} disabled={op !== value.op && rowsCalculationSources(op, fields).length === 0}>
              {t(aggregateKeys[op])}
            </option>
          ))}
        </select>
      </label>
      <label className={fieldLabelClass}>
        {t('rules.calcRowsField')}{' '}
        <select className={controlClass}
          aria-label={t('rules.calcRowsField')}
          value={value.field}
          onChange={(event) => onChange({ ...value, field: event.target.value })}
        >
          {/* A removed column stays visible, next to the error that names it. */}
          {!sources.some((field) => field.key === value.field) && <option value={value.field}>{value.field}</option>}
          {sources.map((field) => <option key={field.key} value={field.key}>{sourceLabel(field)}</option>)}
        </select>
      </label>
    </>
  )
}

function FieldsCalculationFields({ value: parsed, fields, onChange: update }: {
  value: RuleCalculation
  fields: FormFieldInfo[]
  onChange: (value: RuleCalculation) => void
}) {
  const { t } = useLocale()
  const numericFields = numericHeaderFields(fields)
  return (
    <>
      <label className={fieldLabelClass}>
        {t('rules.field')}{' '}
        <select className={controlClass}
          aria-label={t('rules.calcLeftField')}
          value={parsed.left.field}
          onChange={(event) => update({ ...parsed, left: { kind: 'field', field: event.target.value } })}
        >
          {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
        </select>
      </label>
      <label className={fieldLabelClass}>
        {t('rules.conditionOperatorLabel')}{' '}
        <select className={controlClass}
          aria-label={t('rules.calcOperator')}
          value={parsed.op}
          onChange={(event) => update({ ...parsed, op: event.target.value as CalculationOp })}
        >
          {Object.keys(CALCULATION_OPS).map((op) => (
            <option key={op} value={op}>{t(calculationKeys[op])}</option>
          ))}
        </select>
      </label>
      <label className={fieldLabelClass}>
        {t('rules.rightSide')}{' '}
        <select className={controlClass}
          aria-label={t('rules.calcRightKind')}
          value={parsed.right.kind}
          onChange={(event) => update({
            ...parsed,
            right: event.target.value === 'field'
              ? { kind: 'field', field: numericFields[0].key }
              : { kind: 'literal', value: '0' },
          })}
        >
          <option value="field">{t('rules.fieldWord')}</option>
          <option value="literal">{t('rules.numberWord')}</option>
        </select>
      </label>
      {parsed.right.kind === 'field'
        ? (
          <label className={fieldLabelClass}>
            {t('rules.rightField')}{' '}
            <select className={controlClass}
              aria-label={t('rules.calcRightField')}
              value={parsed.right.field}
              onChange={(event) => update({ ...parsed, right: { kind: 'field', field: event.target.value } })}
            >
              {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
            </select>
          </label>
        )
        : (
          <label className={fieldLabelClass}>
            {t('rules.rightNumber')}{' '}
            <input className={controlClass}
              aria-label={t('rules.calcRightNumber')}
              inputMode="decimal"
              value={parsed.right.value}
              onChange={(event) => update({ ...parsed, right: { kind: 'literal', value: event.target.value.trim() } })}
            />
          </label>
        )}
    </>
  )
}

function AdvancedExpression({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
  const { t } = useLocale()
  return (
    <div className="space-y-3">
      <p>{t('rules.advancedNotice')}</p>
      <pre className="max-h-48 overflow-auto rounded-md bg-muted p-3 text-xs">{JSON.stringify(rule.expression)}</pre>
      <Button size="sm" variant="outline" type="button" onClick={() => onChange({
        ...rule,
        expression: rule.kind === 'calculation'
          ? defaultCalculationExpression(fields)
          : conditionToExpression(group('and', [defaultCondition(fields)])),
      })}>
        {t('rules.rebuild')}
      </Button>
    </div>
  )
}

function TestCases({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
  const { t } = useLocale()
  const [fresh, setFresh] = useState('')
  const update = (index: number, test: RuleTestCase) =>
    onChange({ ...rule, tests: rule.tests.map((current, position) => (position === index ? test : current)) })
  const remove = (index: number) => onChange({ ...rule, tests: rule.tests.filter((_, position) => position !== index) })
  const addTest = () => {
    const next: RuleDefinition = {
      ...rule,
      tests: [...rule.tests, { name: `case ${rule.tests.length + 1}`, data: {}, expect: { error: true } }],
    }
    onChange(withFreshExpectations(next))
  }
  const rerun = () => {
    const next = withFreshExpectations(rule)
    const disagreements = next.tests.filter((test) => !runRuleTest(next, test).pass).length
    setFresh(disagreements === 0
      ? `${next.tests.length} ${t('rules.testsAgree')}`
      : `${disagreements} ${t('rules.testsDisagree')}`)
    onChange(next)
  }
  return (
    <fieldset className={groupClass}>
      <legend>{t('rules.testCases')}</legend>
      <p>{t('rules.testCasesHint')}</p>
      {rule.tests.map((test, index) => {
        const outcome = runRuleTest(rule, test)
        return (
          <div className="space-y-3 border-t border-dashed border-border pt-3 first:border-t-0 first:pt-0" key={index}>
            <label className={fieldLabelClass}>
              {t('rules.name')}{' '}
              <input value={test.name ?? ''} onChange={(event) => update(index, { ...test, name: event.target.value })} />
            </label>
            <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
              {fields.filter((field) => field.parent === undefined && field.type !== 'datagrid').map((field) => (
                <TestValue
                  key={field.key}
                  field={field}
                  value={test.data[field.key]}
                  onChange={(value) => update(index, { ...test, data: withTestValue(test.data, field.key, value) })}
                />
              ))}
            </div>
            {fields.filter((field) => field.type === 'datagrid').map((list) => (
              <TestRows
                key={list.key}
                list={list}
                columns={fields.filter((field) => field.parent === list.key && field.type !== 'localisedText')}
                value={test.data[list.key]}
                onChange={(rows) => {
                  // Older Drafts kept one value per column (`lines.amount`), which would hide the rows.
                  const data = Object.fromEntries(Object.entries(test.data)
                    .filter(([key]) => !key.startsWith(`${list.key}.`)))
                  update(index, { ...test, data: withTestValue(data, list.key, rows) })
                }}
              />
            ))}
            <p>
              <StatusBadge
                tone={outcome.pass ? 'success' : 'destructive'}
                icon={outcome.pass ? <CheckCircle2Icon aria-hidden="true" /> : <AlertTriangleIcon aria-hidden="true" />}
              >
                {outcome.pass ? t('rules.expected') : t('rules.stale')}: {describeExpectation(test.expect, t)}
              </StatusBadge>
            </p>
            <Button size="sm" variant="outline" type="button" onClick={() => remove(index)}>{t('rules.removeTest')}</Button>
          </div>
        )
      })}
      <div className="flex flex-wrap items-center gap-2">
        <Button size="sm" variant="outline" type="button" onClick={addTest}>{t('rules.addTestCase')}</Button>
        <Button size="sm" variant="outline" type="button" onClick={rerun}>
          <PlayIcon className="size-3.5" aria-hidden="true" />
          <span>{t('rules.runTests')}</span>
        </Button>
        <span role="status" aria-live="polite" className="text-xs text-muted-foreground">{fresh}</span>
      </div>
    </fieldset>
  )
}

function withTestValue(data: Record<string, TaggedValue>, key: string, value: TaggedValue | undefined): Record<string, TaggedValue> {
  const next = { ...data }
  if (value === undefined) delete next[key]
  else next[key] = value
  return next
}

/** The rows of one Detail List in a test case, in the shape tagFormData gives a submission. */
function TestRows({ list, columns, value, onChange }: {
  list: FormFieldInfo
  columns: FormFieldInfo[]
  value: TaggedValue | undefined
  onChange: (value: TaggedValue) => void
}) {
  const { t } = useLocale()
  const rows = value?.t === 'list' ? value.v.map((row) => (row.t === 'row' ? row.v : {})) : []
  const save = (next: Record<string, TaggedValue>[]) => onChange({ t: 'list', v: next.map((row) => ({ t: 'row', v: row })) })
  return (
    <fieldset className={groupClass}>
      <legend className="px-1 text-sm font-medium">{list.label}</legend>
      {rows.length === 0 && <p className="text-sm text-muted-foreground">{t('rules.testNoRows')}</p>}
      {rows.map((row, index) => (
        <div
          key={index}
          role="group"
          aria-label={`${list.label} ${t('rules.testRow')} ${index + 1}`}
          className="flex flex-wrap items-end gap-3"
        >
          {columns.map((column) => {
            const key = column.localKey ?? column.key
            return (
              <TestValue
                key={key}
                field={column}
                value={row[key]}
                onChange={(cell) => save(rows.map((current, position) => (position === index ? withTestValue(current, key, cell) : current)))}
              />
            )
          })}
          <Button
            size="sm"
            variant="ghost"
            type="button"
            aria-label={`${t('rules.removeTestRow')} ${index + 1}`}
            onClick={() => save(rows.filter((_, position) => position !== index))}
          >
            {t('rules.removeTestRow')}
          </Button>
        </div>
      ))}
      <Button size="sm" variant="outline" type="button" onClick={() => save([...rows, {}])}>{t('rules.addTestRow')}</Button>
    </fieldset>
  )
}

function TestValue({ field, value, onChange }: {
  field: FormFieldInfo
  value: TaggedValue | undefined
  onChange: (value: TaggedValue | undefined) => void
}) {
  const { t } = useLocale()
  if (NUMERIC_COMPONENT_TYPES[field.type]) {
    return (
      <DecimalInput
        label={field.label}
        ariaLabel={`${t('rules.testValue')} ${field.key}`}
        value={value}
        onChange={(text) => {
          if (text.length === 0) onChange(undefined)
          else {
            try {
              onChange(tagFieldValue({ key: field.key, type: field.type }, text))
            } catch {
              // keep the partially typed text; the parent updates once it is a valid decimal
            }
          }
        }}
      />
    )
  }
  if (field.type === 'checkbox') {
    return (
      <label className={fieldLabelClass}>
        {field.label}
        <input className="size-4 accent-primary"
          type="checkbox"
          aria-label={`${t('rules.testValue')} ${field.key}`}
          checked={value?.t === 'bool' && value.v}
          onChange={(event) => onChange({ t: 'bool', v: event.target.checked })}
        />
      </label>
    )
  }
  if (field.type === 'selectboxes') {
    return (
      <label className={fieldLabelClass}>
        {field.label}
        <input className={controlClass}
          aria-label={`${t('rules.testValue')} ${field.key}`}
          value={value?.t === 'list' ? value.v.map((item) => item.t === 'string' ? item.v : '').join(', ') : ''}
          onChange={(event) => {
            const items = event.target.value.split(',').map((item) => item.trim()).filter((item) => item.length > 0)
            onChange(items.length === 0 ? undefined : { t: 'list', v: items.map((item) => ({ t: 'string', v: item })) })
          }}
        />
      </label>
    )
  }
  return (
    <label className={fieldLabelClass}>
      {field.label}
      <input className={controlClass}
        aria-label={`${t('rules.testValue')} ${field.key}`}
        value={value?.t === 'string' ? value.v : ''}
        onChange={(event) => onChange(event.target.value.length === 0 ? undefined : { t: 'string', v: event.target.value })}
      />
    </label>
  )
}

function DecimalInput({ label, ariaLabel, value, onChange }: {
  label: string
  ariaLabel: string
  value: TaggedValue | undefined
  onChange: (text: string) => void
}) {
  const external = value?.t === 'decimal' ? value.v : ''
  const [text, setText] = useState(external)
  const [seen, setSeen] = useState(external)
  if (external !== seen) {
    setSeen(external)
    setText(external)
  }
  return (
    <label className={fieldLabelClass}>
      {label}
      <input className={controlClass}
        aria-label={ariaLabel}
        inputMode="decimal"
        value={text}
        onChange={(event) => {
          setText(event.target.value)
          onChange(event.target.value.trim())
        }}
      />
    </label>
  )
}

function describeExpectation(expect: { value?: TaggedValue; error?: true }, t: (key: StringKey) => string): string {
  if (expect.error) return t('rules.ruleError')
  const value = expect.value
  if (!value) return t('rules.notRecorded')
  switch (value.t) {
    case 'null': return 'null'
    case 'bool': return value.v ? 'true' : 'false'
    case 'decimal': return value.v
    case 'string': return value.v.length === 0 ? t('rules.emptyText') : JSON.stringify(value.v)
    case 'date': return value.v
    case 'datetime': return value.v
    case 'list': return `[${value.v.map((item) => describeTagged(item)).join(', ')}]`
    case 'row': return '{...}'
  }
}

function describeTagged(value: TaggedValue): string {
  if (value.t === 'string') return JSON.stringify(value.v)
  if (value.t === 'decimal') return value.v
  if (value.t === 'bool') return value.v ? 'true' : 'false'
  return value.t
}

function defaultCondition(fields: FormFieldInfo[]): RuleCondition {
  const field = fields[0]
  return condition(field?.key ?? '', 'not_null')
}

function literalForOp(field: FormFieldInfo, op: RuleCondition['op'], current?: TaggedValue): TaggedValue {
  if (op === 'in') return { t: 'list', v: [] }
  if (current && current.t !== 'list') return current
  return defaultLiteral(field)
}

function defaultLiteral(field: FormFieldInfo): TaggedValue {
  if (NUMERIC_COMPONENT_TYPES[field.type]) return { t: 'decimal', v: '0' }
  if (field.type === 'checkbox') return { t: 'bool', v: true }
  if (field.type === 'selectboxes') return { t: 'list', v: [] }
  return { t: 'string', v: '' }
}

function numericHeaderFields(fields: FormFieldInfo[]): FormFieldInfo[] {
  return fields.filter((field) => field.parent === undefined && NUMERIC_COMPONENT_TYPES[field.type])
}

/** Sums the first number column; a list without one can only count its rows. */
function defaultRowsCalculation(fields: FormFieldInfo[]): RowsCalculation {
  const column = rowsCalculationSources('sum', fields)[0]
  return column
    ? { op: 'sum', field: column.key }
    : { op: 'count', field: rowsCalculationSources('count', fields)[0]?.key ?? '' }
}

// With one number field, which is then the target, a calculation over fields could only read
// its own result; a Form with a list starts from the rows instead.
function defaultCalculationExpression(fields: FormFieldInfo[]): RuleDefinition['expression'] {
  return numericHeaderFields(fields).length < 2 && fields.some((field) => field.type === 'datagrid')
    ? rowsCalculationToExpression(defaultRowsCalculation(fields))
    : calculationToExpression(defaultCalculation(fields))
}

function defaultCalculation(fields: FormFieldInfo[]): RuleCalculation {
  const numeric = numericHeaderFields(fields)
  const left = numeric[0]?.key ?? fields[0]?.key ?? ''
  return { op: 'add', left: { kind: 'field', field: left }, right: { kind: 'literal', value: '0' } }
}

function newRule(rules: RuleDefinition[], fields: FormFieldInfo[]): RuleDefinition {
  const first = fields[0]
  const target = fields[1]?.key ?? first.key
  const base = first.key
  let key = `${base}-rule`
  for (let index = 2; rules.some((rule) => rule.key === key); index++) key = `${base}-rule-${index}`
  const rule: RuleDefinition = {
    key,
    name: '',
    kind: 'visibility',
    target,
    expression: conditionToExpression(group('and', [condition(first.key, 'not_null')])),
    tests: [{ name: 'case 1', data: {}, expect: { error: true } }],
  }
  return withFreshExpectations(rule)
}

