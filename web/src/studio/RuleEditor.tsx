// The Studio's visual Rule editor (ADR-0007, issue #71). Creators choose fields,
// operators and values; the editor writes the typed Rule JSON. Nobody types an
// expression. Every Rule carries test cases whose expected values are computed by the
// browser evaluator on each change; Publish re-runs them through the .NET evaluator and
// blocks the Release on disagreement.
import { useMemo, useState } from 'react'
import './rules.css'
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
  CALCULATION_OPS,
  COMPARISON_OPS,
  calculationToExpression,
  condition,
  conditionToExpression,
  expressionToCalculation,
  expressionToCondition,
  group,
  type CalculationOp,
  type ConditionNode,
  type RuleCondition,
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
    <section className="egx-rules" aria-labelledby="egx-rules-title">
      <h2 id="egx-rules-title">{t('rules.title')}</h2>
      <p>{t('rules.description')}</p>
      {rules.length === 0 && <p>{t('rules.empty')}</p>}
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
      <button type="button" onClick={add} disabled={fields.length === 0}>{t('rules.add')}</button>
      {fields.length === 0 && <p>{t('rules.addFieldFirst')}</p>}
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
      ? calculationToExpression(defaultCalculation(fields))
      : conditionToExpression(group('and', [defaultCondition(fields)]))
    const numeric = fields.find((field) => NUMERIC_COMPONENT_TYPES[field.type])
    const target = kind === 'calculation'
      ? numeric?.key ?? first.key
      : fields.find((field) => field.key === rule.target)?.key ?? fields[1]?.key ?? first.key
    onChange({ ...rule, kind, target, expression })
  }

  return (
    <article className="egx-rule" aria-label={`${t('rules.ruleAria')} ${rule.key}`}>
      <div className="egx-rule-header">
        <label>
          {t('rules.key')}{' '}
          <input value={rule.key} onChange={(event) => onChange({ ...rule, key: event.target.value })} />
        </label>
        <label>
          {t('rules.name')}{' '}
          <input value={rule.name ?? ''} onChange={(event) => onChange({ ...rule, name: event.target.value })} />
        </label>
        <label>
          {t('rules.kind')}{' '}
          <select value={rule.kind} onChange={(event) => changeKind(event.target.value as RuleKind)}>
            {Object.keys(RULE_KINDS).map((kind) => (
              <option key={kind} value={kind}>{t(kindKeys[kind as RuleKind])}</option>
            ))}
          </select>
        </label>
        <label>
          {t('rules.field')}{' '}
          <select value={rule.target} onChange={(event) => onChange({ ...rule, target: event.target.value })}>
            {fields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
          </select>
        </label>
        <button type="button" onClick={onRemove}>{t('rules.remove')}</button>
      </div>

      {errors.length > 0 && (
        <ul className="egx-rule-errors" role="alert">
          {errors.map((error) => <li key={error}>{error}</li>)}
        </ul>
      )}

      {rule.kind === 'calculation'
        ? <CalculationEditor rule={rule} fields={fields} onChange={onChange} />
        : <ConditionRuleEditor rule={rule} fields={fields} onChange={onChange} />}

      <TestCases rule={rule} fields={fields} onChange={onChange} />
    </article>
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
      <fieldset className="egx-condition-group">
        <legend>Condition</legend>
        <label>
          {'Match '}
          <select value={node.op} onChange={(event) => onChange({ ...node, op: event.target.value as 'and' | 'or' })}>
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
        <div className="egx-rule-actions">
          <button type="button" onClick={() => onChange({ ...node, children: [...node.children, defaultCondition(fields)] })}>
            Add condition
          </button>
          <button type="button" onClick={() => onChange({
            ...node,
            children: [...node.children, { kind: 'group', op: 'and', children: [defaultCondition(fields)] }],
          })}>
            Add group
          </button>
          {onRemove && <button type="button" onClick={onRemove}>Remove group</button>}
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
    <div className="egx-condition-leaf">
      <label>
        {t('rules.field')}{' '}
        <select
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
      <label>
        {t('rules.conditionOperatorLabel')}{' '}
        <select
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
      {onRemove && <button type="button" onClick={onRemove}>{t('rules.removeShort')}</button>}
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
      <label>
        {t('rules.value')}{' '}
        <select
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
      <label>
        {t('rules.valuesCsv')}{' '}
        <input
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
    <label>
      {t('rules.value')}{' '}
      <input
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
    <label>
      {t('rules.valuesCsv')}{' '}
      <input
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
  const numericFields = fields.filter((field) => NUMERIC_COMPONENT_TYPES[field.type])
  const parsed = expressionToCalculation(rule.expression)
  if (!parsed) return <AdvancedExpression rule={rule} fields={fields} onChange={onChange} />
  if (numericFields.length === 0) return <p>{t('rules.calculationNeedsNumber')}</p>

  const update = (next: RuleCalculation) => onChange({ ...rule, expression: calculationToExpression(next) })
  return (
    <fieldset className="egx-calculation">
      <legend>{t('rules.calculation')}</legend>
      <label>
        {t('rules.field')}{' '}
        <select
          aria-label={t('rules.calcLeftField')}
          value={parsed.left.field}
          onChange={(event) => update({ ...parsed, left: { kind: 'field', field: event.target.value } })}
        >
          {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
        </select>
      </label>
      <label>
        {t('rules.conditionOperatorLabel')}{' '}
        <select
          aria-label={t('rules.calcOperator')}
          value={parsed.op}
          onChange={(event) => update({ ...parsed, op: event.target.value as CalculationOp })}
        >
          {Object.keys(CALCULATION_OPS).map((op) => (
            <option key={op} value={op}>{t(calculationKeys[op])}</option>
          ))}
        </select>
      </label>
      <label>
        {t('rules.rightSide')}{' '}
        <select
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
          <label>
            {t('rules.rightField')}{' '}
            <select
              aria-label={t('rules.calcRightField')}
              value={parsed.right.field}
              onChange={(event) => update({ ...parsed, right: { kind: 'field', field: event.target.value } })}
            >
              {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
            </select>
          </label>
        )
        : (
          <label>
            {t('rules.rightNumber')}{' '}
            <input
              aria-label={t('rules.calcRightNumber')}
              inputMode="decimal"
              value={parsed.right.value}
              onChange={(event) => update({ ...parsed, right: { kind: 'literal', value: event.target.value.trim() } })}
            />
          </label>
        )}
    </fieldset>
  )
}

function AdvancedExpression({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
  const { t } = useLocale()
  return (
    <div className="egx-rule-advanced">
      <p>{t('rules.advancedNotice')}</p>
      <pre>{JSON.stringify(rule.expression)}</pre>
      <button type="button" onClick={() => onChange({
        ...rule,
        expression: rule.kind === 'calculation'
          ? calculationToExpression(defaultCalculation(fields))
          : conditionToExpression(group('and', [defaultCondition(fields)])),
      })}>
        {t('rules.rebuild')}
      </button>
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
    <fieldset className="egx-rule-tests">
      <legend>{t('rules.testCases')}</legend>
      <p>{t('rules.testCasesHint')}</p>
      {rule.tests.map((test, index) => {
        const outcome = runRuleTest(rule, test)
        return (
          <div className="egx-rule-test" key={index}>
            <label>
              {t('rules.name')}{' '}
              <input value={test.name ?? ''} onChange={(event) => update(index, { ...test, name: event.target.value })} />
            </label>
            <div className="egx-rule-test-data">
              {fields.map((field) => (
                <TestValue
                  key={field.key}
                  field={field}
                  value={test.data[field.key]}
                  onChange={(value) => {
                    const data: Record<string, TaggedValue> = { ...test.data }
                    if (value === undefined) delete data[field.key]
                    else data[field.key] = value
                    update(index, { ...test, data })
                  }}
                />
              ))}
            </div>
            <p className={outcome.pass ? 'egx-rule-pass' : 'egx-rule-fail'}>
              {outcome.pass ? t('rules.expected') : t('rules.stale')}: {describeExpectation(test.expect, t)}
            </p>
            <button type="button" onClick={() => remove(index)}>{t('rules.removeTest')}</button>
          </div>
        )
      })}
      <div className="egx-rule-actions">
        <button type="button" onClick={addTest}>{t('rules.addTestCase')}</button>
        <button type="button" onClick={rerun}>{t('rules.runTests')}</button>
        <span role="status" aria-live="polite">{fresh}</span>
      </div>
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
      <label>
        {field.label}
        <input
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
      <label>
        {field.label}
        <input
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
    <label>
      {field.label}
      <input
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
    <label>
      {label}
      <input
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

function defaultCalculation(fields: FormFieldInfo[]): RuleCalculation {
  const numeric = fields.filter((field) => NUMERIC_COMPONENT_TYPES[field.type])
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

