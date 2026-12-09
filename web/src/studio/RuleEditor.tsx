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
import type { FormFieldInfo } from '../forms/schema'
import { NUMERIC_COMPONENT_TYPES, tagFieldValue } from '../rules/formData'
import type { TaggedValue } from '../rules/rule-format'

export interface RuleEditorProps {
  rules: RuleDefinition[]
  fields: FormFieldInfo[]
  onChange: (rules: RuleDefinition[]) => void
}

export default function RuleEditor({ rules, fields, onChange }: RuleEditorProps) {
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
      <h2 id="egx-rules-title">Rules</h2>
      <p>
        Rules control field visibility, conditional required and calculations. Every Rule
        carries test cases; Publish blocks when the browser and server evaluators disagree.
      </p>
      {rules.length === 0 && <p>No Rules yet. Add one to drive this Form’s behaviour.</p>}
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
      <button type="button" onClick={add} disabled={fields.length === 0}>Add Rule</button>
      {fields.length === 0 && <p>Add a field to the Form before creating Rules.</p>}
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
    <article className="egx-rule" aria-label={`Rule ${rule.key}`}>
      <div className="egx-rule-header">
        <label>
          {'Key '}
          <input value={rule.key} onChange={(event) => onChange({ ...rule, key: event.target.value })} />
        </label>
        <label>
          {'Name '}
          <input value={rule.name ?? ''} onChange={(event) => onChange({ ...rule, name: event.target.value })} />
        </label>
        <label>
          {'Kind '}
          <select value={rule.kind} onChange={(event) => changeKind(event.target.value as RuleKind)}>
            {Object.entries(RULE_KINDS).map(([kind, label]) => <option key={kind} value={kind}>{label}</option>)}
          </select>
        </label>
        <label>
          {'Field '}
          <select value={rule.target} onChange={(event) => onChange({ ...rule, target: event.target.value })}>
            {fields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
          </select>
        </label>
        <button type="button" onClick={onRemove}>Remove Rule</button>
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
  const field = fields.find((candidate) => candidate.key === node.field) ?? fields[0]
  const needsValue = node.op !== 'is_null' && node.op !== 'not_null' && node.op !== 'empty'
  return (
    <div className="egx-condition-leaf">
      <label>
        {'Field '}
        <select
          aria-label="Condition field"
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
        {'Operator '}
        <select
          aria-label="Condition operator"
          value={node.op}
          onChange={(event) => {
            const op = event.target.value as RuleCondition['op']
            const needs = op !== 'is_null' && op !== 'not_null' && op !== 'empty'
            onChange(condition(node.field, op, needs ? field ? literalForOp(field, op, node.value) : { t: 'null' } : undefined))
          }}
        >
          {Object.entries(COMPARISON_OPS).map(([op, label]) => <option key={op} value={op}>{label}</option>)}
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
      {onRemove && <button type="button" onClick={onRemove}>Remove</button>}
    </div>
  )
}

function LiteralEditor({ field, op, value, onChange }: {
  field: FormFieldInfo
  op: RuleCondition['op']
  value: TaggedValue | undefined
  onChange: (value: TaggedValue) => void
}) {
  if (op === 'in') return <ListInput field={field} value={value} onChange={onChange} />
  if (NUMERIC_COMPONENT_TYPES[field.type]) {
    return (
      <DecimalInput
        label="Value "
        ariaLabel="Condition value"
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
        {'Value '}
        <select
          aria-label="Condition value"
          value={value?.t === 'bool' && value.v ? 'true' : 'false'}
          onChange={(event) => onChange({ t: 'bool', v: event.target.value === 'true' })}
        >
          <option value="true">Checked</option>
          <option value="false">Unchecked</option>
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
        {'Values (comma separated) '}
        <input
          aria-label="Condition value"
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
      {'Value '}
      <input
        aria-label="Condition value"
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
  const [text, setText] = useState(external)
  const [seen, setSeen] = useState(external)
  if (external !== seen) {
    setSeen(external)
    setText(external)
  }
  return (
    <label>
      {'Values (comma separated) '}
      <input
        aria-label="Condition values"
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
  const numericFields = fields.filter((field) => NUMERIC_COMPONENT_TYPES[field.type])
  const parsed = expressionToCalculation(rule.expression)
  if (!parsed) return <AdvancedExpression rule={rule} fields={fields} onChange={onChange} />
  if (numericFields.length === 0) return <p>A calculation needs a number field.</p>

  const update = (next: RuleCalculation) => onChange({ ...rule, expression: calculationToExpression(next) })
  return (
    <fieldset className="egx-calculation">
      <legend>Calculation</legend>
      <label>
        {'Field '}
        <select
          aria-label="Calculation left field"
          value={parsed.left.field}
          onChange={(event) => update({ ...parsed, left: { kind: 'field', field: event.target.value } })}
        >
          {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
        </select>
      </label>
      <label>
        {'Operator '}
        <select
          aria-label="Calculation operator"
          value={parsed.op}
          onChange={(event) => update({ ...parsed, op: event.target.value as CalculationOp })}
        >
          {Object.entries(CALCULATION_OPS).map(([op, label]) => <option key={op} value={op}>{label}</option>)}
        </select>
      </label>
      <label>
        {'Right side '}
        <select
          aria-label="Calculation right kind"
          value={parsed.right.kind}
          onChange={(event) => update({
            ...parsed,
            right: event.target.value === 'field'
              ? { kind: 'field', field: numericFields[0].key }
              : { kind: 'literal', value: '0' },
          })}
        >
          <option value="field">field</option>
          <option value="literal">number</option>
        </select>
      </label>
      {parsed.right.kind === 'field'
        ? (
          <label>
            {'Right field '}
            <select
              aria-label="Calculation right field"
              value={parsed.right.field}
              onChange={(event) => update({ ...parsed, right: { kind: 'field', field: event.target.value } })}
            >
              {numericFields.map((field) => <option key={field.key} value={field.key}>{field.label} ({field.key})</option>)}
            </select>
          </label>
        )
        : (
          <label>
            {'Right number '}
            <input
              aria-label="Calculation right number"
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
  return (
    <div className="egx-rule-advanced">
      <p>This condition was not made in the visual editor. Rebuild it from fields to edit it.</p>
      <pre>{JSON.stringify(rule.expression)}</pre>
      <button type="button" onClick={() => onChange({
        ...rule,
        expression: rule.kind === 'calculation'
          ? calculationToExpression(defaultCalculation(fields))
          : conditionToExpression(group('and', [defaultCondition(fields)])),
      })}>
        Rebuild
      </button>
    </div>
  )
}

function TestCases({ rule, fields, onChange }: { rule: RuleDefinition; fields: FormFieldInfo[]; onChange: (rule: RuleDefinition) => void }) {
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
    setFresh(disagreements === 0 ? `${next.tests.length} test cases agree with the browser evaluator.` : `${disagreements} test cases disagree; Publish will block.`)
    onChange(next)
  }
  return (
    <fieldset className="egx-rule-tests">
      <legend>Test cases</legend>
      <p>Values are typed Rule data; blank is null. Publish runs every case through the .NET evaluator.</p>
      {rule.tests.map((test, index) => {
        const outcome = runRuleTest(rule, test)
        return (
          <div className="egx-rule-test" key={index}>
            <label>
              {'Name '}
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
              {outcome.pass ? 'Expected' : 'Stale'}: {describeExpectation(test.expect)}
            </p>
            <button type="button" onClick={() => remove(index)}>Remove test</button>
          </div>
        )
      })}
      <div className="egx-rule-actions">
        <button type="button" onClick={addTest}>Add test case</button>
        <button type="button" onClick={rerun}>Run tests</button>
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
  if (NUMERIC_COMPONENT_TYPES[field.type]) {
    return (
      <DecimalInput
        label={field.label}
        ariaLabel={`Test value ${field.key}`}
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
          aria-label={`Test value ${field.key}`}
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
          aria-label={`Test value ${field.key}`}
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
        aria-label={`Test value ${field.key}`}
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

function describeExpectation(expect: { value?: TaggedValue; error?: true }): string {
  if (expect.error) return 'rule error'
  const value = expect.value
  if (!value) return 'not recorded'
  switch (value.t) {
    case 'null': return 'null'
    case 'bool': return value.v ? 'true' : 'false'
    case 'decimal': return value.v
    case 'string': return value.v.length === 0 ? '(empty text)' : JSON.stringify(value.v)
    case 'date': return value.v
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

