import { ChoiceSelect } from './ChoiceSelect'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  AlertTriangleIcon, CheckIcon, ChevronDownIcon, ChevronRightIcon, CodeIcon, CopyIcon,
  DatabaseIcon, LockKeyholeIcon, SaveIcon, ShieldCheckIcon, Trash2Icon, Undo2Icon, WebhookIcon, WorkflowIcon,
} from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import { cn } from '../ui/lib/utils'
import { DeleteDraftDialog } from './DeleteDraftDialog'
import { fetchDefinitionJson, listAppDefinitions, useDefinitionDraft } from './definitionDraft'

export interface RolePermissionsEditorProps {
  application: string
  definitionKey: string
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

interface PermissionGrant {
  action: string
  entity: string
  field?: string
}

interface DataModelMeta {
  key: string
  fields: string[]
}

type PresetId = 'readOnly' | 'requester' | 'reviewer' | 'fullAccess'

const RESERVED_CAPABILITIES: readonly {
  entity: 'Form' | 'HumanTask' | 'PersonalToken'
  action: 'view' | 'reassign' | 'manage'
  actionKey: 'rolePerms.action.view' | 'rolePerms.action.reassign' | 'rolePerms.action.manage'
  resourceKey: 'rolePerms.resource.Form' | 'rolePerms.resource.HumanTask' | 'rolePerms.resource.PersonalToken'
}[] = [
  { entity: 'Form', action: 'view', actionKey: 'rolePerms.action.view', resourceKey: 'rolePerms.resource.Form' },
  { entity: 'HumanTask', action: 'reassign', actionKey: 'rolePerms.action.reassign', resourceKey: 'rolePerms.resource.HumanTask' },
  { entity: 'PersonalToken', action: 'manage', actionKey: 'rolePerms.action.manage', resourceKey: 'rolePerms.resource.PersonalToken' },
]

const normalizeGrant = (grant: PermissionGrant): PermissionGrant =>
  grant.field && grant.field.length > 0
    ? { action: grant.action, entity: grant.entity, field: grant.field }
    : { action: grant.action, entity: grant.entity }

const grantId = (grant: PermissionGrant) => `${grant.action}\0${grant.entity}\0${grant.field ?? ''}`

function deduplicateGrants(grants: readonly PermissionGrant[]): PermissionGrant[] {
  const seen = new Set<string>()
  const result: PermissionGrant[] = []
  for (const grant of grants) {
    const normalized = normalizeGrant(grant)
    const id = grantId(normalized)
    if (!seen.has(id)) { seen.add(id); result.push(normalized) }
  }
  return result
}

const serializeRolePermissions = (grants: readonly PermissionGrant[], partnerRole = false) =>
  JSON.stringify(
    { permissions: deduplicateGrants(grants), ...(partnerRole ? { partnerRole: true } : {}) },
    null,
    2,
  )

function parseRolePermissionsJson(parsed: unknown): PermissionGrant[] | null {
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return null
  if (!('permissions' in parsed) || !Array.isArray(parsed.permissions)) return null
  const grants: PermissionGrant[] = []
  for (const entry of parsed.permissions) {
    if (typeof entry !== 'object' || entry === null) return null
    const item = entry as Record<string, unknown>
    grants.push(normalizeGrant({
      action: typeof item.action === 'string' ? item.action : '',
      entity: typeof item.entity === 'string' ? item.entity : '',
      field: typeof item.field === 'string' ? item.field : undefined,
    }))
  }
  return deduplicateGrants(grants)
}

function isKnownGrant(
  grant: PermissionGrant,
  entityFields: ReadonlyMap<string, ReadonlySet<string>>,
  workflows: ReadonlySet<string>,
  endpoints: ReadonlySet<string>,
): boolean {
  const field = grant.field ?? ''
  if (field === '' && RESERVED_CAPABILITIES.some((c) => c.entity === grant.entity && c.action === grant.action)) return true
  if (grant.entity === 'Workflow' && grant.action === 'start' && field !== '' && workflows.has(field)) return true
  if (field === '' && grant.action === 'invoke' && endpoints.has(grant.entity)) return true
  const fields = entityFields.get(grant.entity)
  if (!fields) return false
  if (field === '') return grant.action === 'read' || grant.action === 'create'
  return (grant.action === 'read' || grant.action === 'write') && fields.has(field)
}

function ToggleChip({ label, pressed, disabled, onToggle, ariaLabel }: {
  label: string; pressed: boolean; disabled: boolean; onToggle: () => void; ariaLabel?: string
}) {
  return (
    <button
      type="button" disabled={disabled} aria-pressed={pressed} aria-label={ariaLabel ?? label} onClick={onToggle}
      className={cn(
        'inline-flex min-h-8 max-md:min-h-11 items-center gap-1.5 rounded-lg border px-2.5 py-1 text-xs font-medium transition-colors',
        'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] disabled:cursor-not-allowed disabled:opacity-50',
        pressed ? 'border-primary bg-[var(--primary-soft)] text-primary' : 'border-border bg-background text-muted-foreground hover:text-foreground',
      )}
    >
      {pressed && <CheckIcon className="size-3.5 shrink-0" aria-hidden="true" />}
      <span>{label}</span>
    </button>
  )
}

export function RolePermissionsEditor({
  application, definitionKey, onSaved, onDeleted, onDirtyChange,
}: RolePermissionsEditorProps) {
  const { t, locale } = useLocale()
  const [permissions, setPermissions] = useState<PermissionGrant[]>([])
  const [partnerRole, setPartnerRole] = useState(false)
  const [dataModels, setDataModels] = useState<DataModelMeta[]>([])
  const [workflows, setWorkflows] = useState<string[]>([])
  const [endpoints, setEndpoints] = useState<string[]>([])
  const [otherRoles, setOtherRoles] = useState<string[]>([])
  const [metadataLoaded, setMetadataLoaded] = useState(false)
  const [expandedEntities, setExpandedEntities] = useState<Record<string, boolean>>({})
  const [copySource, setCopySource] = useState('')
  const [deleteOpen, setDeleteOpen] = useState(false)
  const [copied, setCopied] = useState(false)
  const deleteTriggerRef = useRef<HTMLButtonElement | null>(null)

  const onApplyContent = useCallback((rawContent: string | null): string | null => {
    if (rawContent === null) { setPermissions([]); setPartnerRole(false); return serializeRolePermissions([]) }
    let parsed: unknown
    try { parsed = JSON.parse(rawContent) } catch { return null }
    const next = parseRolePermissionsJson(parsed)
    if (!next) return null
    const partner = typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)
      && (parsed as Record<string, unknown>).partnerRole === true
    setPermissions(next)
    setPartnerRole(partner)
    return serializeRolePermissions(next, partner)
  }, [])

  const serialized = useMemo(() => serializeRolePermissions(permissions, partnerRole), [partnerRole, permissions])
  const draft = useDefinitionDraft({
    application, kind: 'RolePermissions', definitionKey, currentSerialized: serialized,
    onApplyContent, onSaved, onDeleted, onDirtyChange,
  })

  useEffect(() => {
    const controller = new AbortController()
    void (async () => {
      try {
        const defs = await listAppDefinitions(application, controller.signal)
        if (controller.signal.aborted) return
        const modelKeys = defs.filter((i) => i.kind === 'DataModel').map((i) => i.key).sort()
        const models = await Promise.all(modelKeys.map(async (key): Promise<DataModelMeta> => {
          const json = await fetchDefinitionJson(application, 'DataModel', key, controller.signal).catch(() => null)
          const fields: string[] = []
          if (typeof json === 'object' && json !== null && 'fields' in json && Array.isArray(json.fields)) {
            for (const f of json.fields) {
              if (typeof f !== 'object' || f === null || !('name' in f) || typeof f.name !== 'string') continue
              fields.push(f.name)
              // Detail Rows sub-fields have their own permissions, as "list.sub" (ADR-0057).
              if (!('fields' in f) || !Array.isArray(f.fields)) continue
              for (const sub of f.fields)
                if (typeof sub === 'object' && sub !== null && 'name' in sub && typeof sub.name === 'string')
                  fields.push(`${f.name}.${sub.name}`)
            }
          }
          return { key, fields }
        }))
        if (controller.signal.aborted) return
        setDataModels(models)
        setWorkflows(defs.filter((i) => i.kind === 'Workflow').map((i) => i.key).sort())
        setEndpoints(defs.filter((i) => i.kind === 'Endpoint').map((i) => i.key).sort())
        setOtherRoles(defs.filter((i) => i.kind === 'RolePermissions' && i.key !== definitionKey).map((i) => i.key).sort())
        setMetadataLoaded(true)
      } catch { if (!controller.signal.aborted) setMetadataLoaded(true) }
    })()
    return () => controller.abort()
  }, [application, definitionKey])

  const entityFieldsMap = useMemo(() => {
    const map = new Map<string, Set<string>>()
    for (const model of dataModels) map.set(model.key, new Set(model.fields))
    return map
  }, [dataModels])
  const workflowSet = useMemo(() => new Set(workflows), [workflows])
  const endpointSet = useMemo(() => new Set(endpoints), [endpoints])
  const grantedSet = useMemo(() => new Set(permissions.map(grantId)), [permissions])

  const unknownPermissions = useMemo(
    () => (metadataLoaded ? permissions.filter((g) => !isKnownGrant(g, entityFieldsMap, workflowSet, endpointSet)) : []),
    [endpointSet, entityFieldsMap, metadataLoaded, permissions, workflowSet],
  )

  const readOnly = !draft.canEdit
  const disabled = readOnly || draft.saving

  const hasGrant = useCallback(
    (action: string, entity: string, field?: string) => grantedSet.has(grantId(normalizeGrant({ action, entity, field }))),
    [grantedSet],
  )

  function toggleGrant(action: string, entity: string, field?: string) {
    draft.clearFeedback()
    const target = normalizeGrant({ action, entity, field })
    const id = grantId(target)
    setPermissions((c) => (c.some((item) => grantId(item) === id) ? c.filter((item) => grantId(item) !== id) : [...c, target]))
  }

  function hideField(entity: string, field: string) {
    draft.clearFeedback()
    setPermissions((c) => c.filter((g) => !(g.entity === entity && g.field === field && (g.action === 'read' || g.action === 'write'))))
  }

  function applyPreset(preset: PresetId) {
    draft.clearFeedback()
    const preservedUnknown = metadataLoaded
      ? permissions.filter((g) => !isKnownGrant(g, entityFieldsMap, workflowSet, endpointSet)) : []
    const next: PermissionGrant[] = [...preservedUnknown]
    const grant = (action: string, entity: string, field?: string) => next.push(normalizeGrant({ action, entity, field }))

    for (const model of dataModels) {
      grant('read', model.key)
      if (preset === 'requester' || preset === 'fullAccess') grant('create', model.key)
      for (const field of model.fields) {
        grant('read', model.key, field)
        if (preset !== 'readOnly') grant('write', model.key, field)
      }
    }
    if (preset === 'requester' || preset === 'fullAccess') {
      for (const wf of workflows) grant('start', 'Workflow', wf)
    }
    if (preset === 'fullAccess') {
      for (const ep of endpoints) grant('invoke', ep)
      for (const cap of RESERVED_CAPABILITIES) grant(cap.action, cap.entity)
    } else {
      grant('view', 'Form')
      if (preset === 'reviewer') grant('reassign', 'HumanTask')
    }
    setPermissions(deduplicateGrants(next))
  }

  async function handleCopyFromRole(roleKey: string) {
    if (!roleKey) return
    setCopySource(roleKey)
    draft.clearFeedback()
    const json = await fetchDefinitionJson(application, 'RolePermissions', roleKey).catch(() => null)
    const parsed = parseRolePermissionsJson(json)
    if (parsed) setPermissions(parsed)
    setCopySource('')
  }

  async function handleCopyJson() {
    try {
      await navigator.clipboard?.writeText(serialized)
      setCopied(true)
      window.setTimeout(() => setCopied(false), 1800)
    } catch { setCopied(false) }
  }

  const summaryLines = useMemo(() => {
    const sep = locale === 'ar' ? '، ' : ', '
    const lines: string[] = []
    for (const model of dataModels) {
      const entityActions: string[] = []
      if (hasGrant('read', model.key)) entityActions.push(t('rolePerms.action.read'))
      if (hasGrant('create', model.key)) entityActions.push(t('rolePerms.action.create'))
      const fieldNotes = model.fields.flatMap((field) => {
        const acts: string[] = []
        if (hasGrant('read', model.key, field)) acts.push(t('rolePerms.action.read'))
        if (hasGrant('write', model.key, field)) acts.push(t('rolePerms.action.write'))
        return acts.length > 0 ? [`${field} (${acts.join(sep)})`] : []
      })
      if (entityActions.length > 0 || fieldNotes.length > 0) {
        lines.push(`${model.key}: ${[...(entityActions.length > 0 ? [entityActions.join(sep)] : []), ...(fieldNotes.length > 0 ? [fieldNotes.join(sep)] : [])].join(' · ')}`)
      }
    }
    const startable = workflows.filter((wf) => hasGrant('start', 'Workflow', wf))
    if (startable.length > 0) lines.push(`${t('rolePerms.workflowsGroup')}: ${startable.join(sep)}`)
    const invocable = endpoints.filter((ep) => hasGrant('invoke', ep))
    if (invocable.length > 0) lines.push(`${t('rolePerms.endpointsGroup')}: ${invocable.join(sep)}`)
    const capabilities = RESERVED_CAPABILITIES.filter((cap) => hasGrant(cap.action, cap.entity)).map((cap) => t(cap.actionKey))
    if (capabilities.length > 0) lines.push(`${t('rolePerms.platformGroup')}: ${capabilities.join(sep)}`)
    for (const unknown of unknownPermissions) {
      lines.push(`${unknown.action} · ${unknown.entity}${unknown.field ? `.${unknown.field}` : ''} (${t('rolePerms.unknownFlag')})`)
    }
    return lines
  }, [dataModels, endpoints, hasGrant, locale, t, unknownPermissions, workflows])

  if (draft.loadError) {
    return (
      <Alert variant="destructive">
        <AlertDescription>{t(draft.loadError.key)}{draft.loadError.detail ? ` (${draft.loadError.detail})` : ''}</AlertDescription>
      </Alert>
    )
  }
  if (!draft.loaded) {
    return (
      <div role="status" aria-label={t('common.loading')} className="space-y-4">
        <Skeleton className="h-24 w-full" /><Skeleton className="h-64 w-full" />
      </div>
    )
  }

  return (
    <div className="space-y-5">
      {draft.validation.messages.length > 0 && (
        <Alert variant="destructive">
          <AlertDescription className="space-y-1">
            {draft.validation.messages.map((message, index) => <p key={index}>{message}</p>)}
          </AlertDescription>
        </Alert>
      )}
      {readOnly && <Alert variant="info"><AlertDescription>{t('studio.readOnly')}</AlertDescription></Alert>}

      <Card>
        <CardHeader className="border-b border-border pb-4">
          <div className="flex flex-wrap items-center justify-between gap-3">
            <CardTitle className="flex items-center gap-2 text-base font-semibold">
              <ShieldCheckIcon className="size-4 text-primary" aria-hidden="true" />
              <span>{t('rolePerms.title').replace('{role}', definitionKey)}</span>
            </CardTitle>
            {otherRoles.length > 0 && (
              <div className="flex items-center gap-2">
                <label htmlFor="rp-copy-role" className="text-xs font-medium text-muted-foreground">{t('rolePerms.copyFrom')}</label>
                <ChoiceSelect
                  id="rp-copy-role" label={t('rolePerms.copyFrom')} disabled={disabled} value={copySource}
                  placeholder={t('rolePerms.copyPlaceholder')} onChange={(next) => void handleCopyFromRole(next)}
                  options={otherRoles.map((role) => ({ value: role, label: role }))}
                />
              </div>
            )}
          </div>
        </CardHeader>
        <CardContent className="space-y-3 pt-4">
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">{t('rolePerms.presets')}:</span>
            {(['readOnly', 'requester', 'reviewer', 'fullAccess'] as const).map((preset) => (
              <Button key={preset} type="button" variant="outline" size="sm" disabled={disabled} onClick={() => applyPreset(preset)}>
                {t(`rolePerms.preset.${preset}` as const)}
              </Button>
            ))}
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <ToggleChip
              label={t('rolePerms.partnerRole')} pressed={partnerRole} disabled={disabled}
              onToggle={() => { draft.clearFeedback(); setPartnerRole((current) => !current) }}
            />
            <span className="text-xs text-muted-foreground">{t('rolePerms.partnerRoleHint')}</span>
          </div>
          {permissions.length === 0 && <p className="text-xs text-muted-foreground">{t('rolePerms.emptyHint')}</p>}
        </CardContent>
      </Card>

      <div className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_22rem] lg:items-start">
        <div className="space-y-5">
          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="flex items-center gap-2 text-sm font-semibold">
                <DatabaseIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('rolePerms.entitiesGroup')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="divide-y divide-border p-0">
              {dataModels.length === 0 ? (
                <p className="px-4 py-5 text-sm text-muted-foreground">{t('rolePerms.noEntities')}</p>
              ) : dataModels.map((model) => {
                const isExpanded = expandedEntities[model.key] === true
                const fieldsPanelId = `rp-fields-${model.key}`
                return (
                  <div key={model.key} className="px-4 py-3">
                    <div className="flex flex-wrap items-center justify-between gap-3">
                      <button
                        type="button" aria-expanded={isExpanded} aria-controls={fieldsPanelId}
                        onClick={() => setExpandedEntities((c) => ({ ...c, [model.key]: !isExpanded }))}
                        className="inline-flex min-h-8 items-center gap-1.5 rounded-md px-1.5 text-sm font-semibold text-foreground outline-none hover:bg-muted focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
                      >
                        {isExpanded
                          ? <ChevronDownIcon className="size-4 text-muted-foreground" aria-hidden="true" />
                          : <ChevronRightIcon className="size-4 text-muted-foreground rtl:rotate-180" aria-hidden="true" />}
                        <span>{model.key} </span>
                        <Badge variant="secondary" className="ms-1 text-[0.6875rem] font-normal">
                          {t('rolePerms.fieldsToggle').replace('{count}', String(model.fields.length))}
                        </Badge>
                      </button>
                      <div className="flex flex-wrap items-center gap-2">
                        <ToggleChip
                          label={t('rolePerms.action.read')} ariaLabel={`${model.key} ${t('rolePerms.action.read')}`}
                          pressed={hasGrant('read', model.key)} disabled={disabled} onToggle={() => toggleGrant('read', model.key)}
                        />
                        <ToggleChip
                          label={t('rolePerms.action.create')} ariaLabel={`${model.key} ${t('rolePerms.action.create')}`}
                          pressed={hasGrant('create', model.key)} disabled={disabled} onToggle={() => toggleGrant('create', model.key)}
                        />
                      </div>
                    </div>

                    {isExpanded && (
                      <div id={fieldsPanelId} className="mt-3 space-y-2 border-s-2 border-border ps-4">
                        {model.fields.length === 0 ? (
                          <p className="text-xs text-muted-foreground">{t('rolePerms.noFields')}</p>
                        ) : model.fields.map((field) => (
                          <div key={field} className="flex flex-wrap items-center justify-between gap-2 py-1">
                            <span className="font-mono text-xs text-foreground">{field}</span>
                            <div className="flex items-center gap-2">
                              <ToggleChip
                                label={t('rolePerms.action.hidden')} ariaLabel={`${model.key}.${field} ${t('rolePerms.action.hidden')}`}
                                pressed={!hasGrant('read', model.key, field) && !hasGrant('write', model.key, field)} disabled={disabled}
                                onToggle={() => hideField(model.key, field)}
                              />
                              <ToggleChip
                                label={t('rolePerms.action.read')} ariaLabel={`${model.key}.${field} ${t('rolePerms.action.read')}`}
                                pressed={hasGrant('read', model.key, field)} disabled={disabled} onToggle={() => toggleGrant('read', model.key, field)}
                              />
                              <ToggleChip
                                label={t('rolePerms.action.write')} ariaLabel={`${model.key}.${field} ${t('rolePerms.action.write')}`}
                                pressed={hasGrant('write', model.key, field)} disabled={disabled} onToggle={() => toggleGrant('write', model.key, field)}
                              />
                            </div>
                          </div>
                        ))}
                      </div>
                    )}
                  </div>
                )
              })}
            </CardContent>
          </Card>

          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="flex items-center gap-2 text-sm font-semibold">
                <WorkflowIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('rolePerms.workflowsGroup')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="divide-y divide-border p-0">
              {workflows.length === 0 ? (
                <p className="px-4 py-5 text-sm text-muted-foreground">{t('rolePerms.noWorkflows')}</p>
              ) : workflows.map((wf) => (
                <div key={wf} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                  <span className="text-sm font-medium text-foreground">{wf}</span>
                  <ToggleChip
                    label={t('rolePerms.action.start')} ariaLabel={`${wf} ${t('rolePerms.action.start')}`}
                    pressed={hasGrant('start', 'Workflow', wf)} disabled={disabled} onToggle={() => toggleGrant('start', 'Workflow', wf)}
                  />
                </div>
              ))}
            </CardContent>
          </Card>

          {endpoints.length > 0 && (
            <Card>
              <CardHeader className="border-b border-border pb-3">
                <CardTitle className="flex items-center gap-2 text-sm font-semibold">
                  <WebhookIcon className="size-4 text-primary" aria-hidden="true" />
                  <span>{t('rolePerms.endpointsGroup')}</span>
                </CardTitle>
              </CardHeader>
              <CardContent className="divide-y divide-border p-0">
                {endpoints.map((endpoint) => (
                  <div key={endpoint} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                    <span className="text-sm font-medium text-foreground">{endpoint}</span>
                    <ToggleChip
                      label={t('rolePerms.action.invoke')} ariaLabel={`${endpoint} ${t('rolePerms.action.invoke')}`}
                      pressed={hasGrant('invoke', endpoint)} disabled={disabled} onToggle={() => toggleGrant('invoke', endpoint)}
                    />
                  </div>
                ))}
              </CardContent>
            </Card>
          )}

          <Card>
            <CardHeader className="border-b border-border pb-3">
              <CardTitle className="flex items-center gap-2 text-sm font-semibold">
                <LockKeyholeIcon className="size-4 text-primary" aria-hidden="true" />
                <span>{t('rolePerms.platformGroup')}</span>
              </CardTitle>
            </CardHeader>
            <CardContent className="divide-y divide-border p-0">
              {RESERVED_CAPABILITIES.map((cap) => (
                <div key={`${cap.entity}.${cap.action}`} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                  <span className="text-sm font-medium text-foreground">{t(cap.resourceKey)}</span>
                  <ToggleChip
                    label={t(cap.actionKey)} ariaLabel={`${cap.entity} ${cap.action}`}
                    pressed={hasGrant(cap.action, cap.entity)} disabled={disabled} onToggle={() => toggleGrant(cap.action, cap.entity)}
                  />
                </div>
              ))}
            </CardContent>
          </Card>

          {unknownPermissions.length > 0 && (
            <Card className="border-[var(--warning-border)]">
              <CardHeader className="border-b border-[var(--warning-border)] pb-3">
                <CardTitle className="flex items-center gap-2 text-sm font-semibold text-[var(--warning-fg)]">
                  <AlertTriangleIcon className="size-4 shrink-0" aria-hidden="true" />
                  <span>{t('rolePerms.unknownGroup')}</span>
                </CardTitle>
              </CardHeader>
              <CardContent className="divide-y divide-border p-0">
                {unknownPermissions.map((grant) => (
                  <div key={grantId(grant)} className="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                    <div className="flex flex-wrap items-center gap-2">
                      <StatusBadge tone="warning">{t('rolePerms.unknownFlag')}</StatusBadge>
                      <span className="font-mono text-xs text-foreground">
                        {grant.action} · {grant.entity}{grant.field ? `.${grant.field}` : ''}
                      </span>
                    </div>
                    {!readOnly && (
                      <Button
                        type="button" variant="ghost" size="sm" disabled={disabled}
                        onClick={() => { draft.clearFeedback(); setPermissions((c) => c.filter((item) => grantId(item) !== grantId(grant))) }}
                      >
                        {t('rolePerms.removeUnknown')}
                      </Button>
                    )}
                  </div>
                ))}
              </CardContent>
            </Card>
          )}

          <details className="rounded-xl border border-border bg-card">
            <summary className="flex cursor-pointer items-center gap-2 px-4 py-3 text-sm font-medium text-muted-foreground hover:text-foreground">
              <CodeIcon className="size-4" aria-hidden="true" />
              <span>{t('studio.viewAsJson')}</span>
            </summary>
            <div className="space-y-2 border-t border-border px-4 py-3">
              <div className="flex justify-end">
                <Button type="button" variant="outline" size="sm" onClick={() => void handleCopyJson()}>
                  {copied ? <CheckIcon aria-hidden="true" /> : <CopyIcon aria-hidden="true" />}
                  <span>{copied ? t('studio.copied') : t('studio.copy')}</span>
                </Button>
              </div>
              <pre className="overflow-x-auto rounded-lg border border-border bg-muted/50 p-3 font-mono text-xs text-foreground [direction:ltr] text-start">
                {serialized}
              </pre>
            </div>
          </details>
        </div>

        <Card className="lg:sticky lg:top-6">
          <CardHeader className="border-b border-border pb-4">
            <CardTitle className="text-sm font-semibold">{t('rolePerms.summaryTitle')}</CardTitle>
          </CardHeader>
          <CardContent className="pt-4">
            {summaryLines.length === 0 ? (
              <p className="text-sm text-muted-foreground">{t('rolePerms.summaryEmpty')}</p>
            ) : (
              <ul className="space-y-2 text-sm text-foreground">
                {summaryLines.map((line, index) => (
                  <li key={index} className="rounded-lg border border-border bg-muted/30 px-3 py-2 text-xs leading-relaxed">
                    {line}
                  </li>
                ))}
              </ul>
            )}
          </CardContent>
        </Card>
      </div>

      {!readOnly && (
        <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-sm">
          <div className="flex items-center gap-2">
            {draft.isNew || draft.isDirty ? (
              <Badge variant={draft.isDirty ? 'gold' : 'secondary'}>
                {t(draft.isNew ? 'studio.notPublished' : 'studio.differsFromActive')}
              </Badge>
            ) : draft.notice && (
              <Badge variant="success" role="status" aria-live="polite">{draft.notice}</Badge>
            )}
            <span className="text-xs text-muted-foreground egx-tabular">
              {t('studio.draftRevision').replace('{revision}', String(draft.revision))}
            </span>
          </div>
          <div className="flex flex-wrap items-center gap-2.5">
            {draft.hasActive && (
              <Button type="button" variant="outline" disabled={draft.saving} onClick={() => void draft.discard()}>
                <Undo2Icon aria-hidden="true" /><span>{t('studio.discard')}</span>
              </Button>
            )}
            {!draft.isNew && !draft.hasActive && (
              <Button type="button" variant="destructive" disabled={draft.saving} ref={deleteTriggerRef} onClick={() => setDeleteOpen(true)}>
                <Trash2Icon aria-hidden="true" /><span>{t('studio.deleteDraft')}</span>
              </Button>
            )}
            <Button type="button" loading={draft.saving} disabled={draft.saving} onClick={() => void draft.save(serialized)}>
              <SaveIcon aria-hidden="true" /><span>{t('studio.saveDraft')}</span>
            </Button>
          </div>
        </div>
      )}

      <DeleteDraftDialog
        open={deleteOpen} mode="delete" definitionLabel={`RolePermissions · ${definitionKey}`} busy={draft.saving}
        triggerRef={deleteTriggerRef} onOpenChange={setDeleteOpen}
        onConfirm={() => { setDeleteOpen(false); void draft.remove() }}
      />
    </div>
  )
}
