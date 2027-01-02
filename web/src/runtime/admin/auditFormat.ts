// #416: humanisers for the Admin audit screen. Everything here turns stored event types,
// detail keys and raw values into readable text; no JSON ever reaches the screen.
import { formatDate } from '../../i18n/format'
import { t as translate, type Locale, type StringKey } from '../../i18n/strings'

export type AuditRow = {
  seq: number
  occurredAt: string
  eventType: string
  actor: string
  actorName?: string | null
  applicationName?: string | null
  details: Record<string, unknown>
}

const LABEL_KEYS: Record<string, StringKey> = {
  application: 'audit.label.application',
  application_slug: 'audit.label.applicationSlug',
  applicationId: 'audit.label.applicationId',
  username: 'audit.label.username',
  kind: 'audit.label.kind',
  key: 'audit.label.key',
  revision: 'audit.label.revision',
  role: 'audit.label.role',
  user: 'audit.label.user',
  group: 'audit.label.group',
  name: 'audit.label.name',
  email: 'audit.label.email',
  reason: 'audit.label.reason',
  outcome: 'audit.label.outcome',
  assigneeId: 'audit.label.assigneeId',
  humanTaskId: 'audit.label.humanTaskId',
  count: 'audit.label.count',
  from: 'audit.label.from',
  to: 'audit.label.to',
  periodStart: 'audit.label.periodStart',
  endpointKey: 'audit.label.endpointKey',
  blocks: 'audit.label.blocks',
  service: 'audit.label.service',
  clientId: 'audit.label.clientId',
  tokenId: 'audit.label.tokenId',
  partner: 'audit.label.partner',
  release: 'audit.label.release',
  previous: 'audit.label.previous',
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const ISO_DATE_TIME = /^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?$/

/** Splits `.`, `_`, `-` and camelCase, then sentence-cases the words. */
export function humanizeKey(raw: string): string {
  const words = raw
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .split(/[._\-\s]+/)
    .filter(Boolean)
    .map(word => word.toLowerCase())
  if (words.length === 0) return raw
  return [words[0][0].toUpperCase() + words[0].slice(1), ...words.slice(1)].join(' ')
}

export const eventLabel = (eventType: string): string => humanizeKey(eventType)

export function detailLabel(key: string, locale: Locale): string {
  const stringKey = LABEL_KEYS[key]
  return stringKey ? translate(locale, stringKey) : humanizeKey(key)
}

export const isUuid = (value: string): boolean => UUID.test(value)

export function isIsoDateTime(value: string): boolean {
  return ISO_DATE_TIME.test(value) && !Number.isNaN(Date.parse(value))
}

export function shortId(value: string): string {
  return isUuid(value) ? `${value.slice(0, 8)}…` : value
}

function friendlyString(value: string, locale: Locale): string {
  const lowered = value.toLowerCase()
  if (lowered === 'true' || lowered === 'false')
    return lowered === 'true'
      ? translate(locale, 'admin.auditYes')
      : translate(locale, 'admin.auditNo')
  if (isIsoDateTime(value)) return formatDate(locale, value)
  if (isUuid(value)) return shortId(value)
  return value
}

/** Plain text for summaries; nested values become readable pairs or lists, never JSON. */
export function displayValue(value: unknown, locale: Locale): string {
  if (value === null || value === undefined || value === '') return '—'
  if (typeof value === 'boolean')
    return value ? translate(locale, 'admin.auditYes') : translate(locale, 'admin.auditNo')
  if (typeof value === 'string') return friendlyString(value, locale)
  if (Array.isArray(value)) return value.map(item => displayValue(item, locale)).join(' · ')
  if (typeof value === 'object') {
    return Object.entries(value as Record<string, unknown>)
      .map(([key, nested]) => `${detailLabel(key, locale)}: ${displayValue(nested, locale)}`)
      .join(' · ')
  }
  return String(value)
}

export function actorLabel(row: AuditRow, locale: Locale): string {
  if (row.actor === 'system') return translate(locale, 'admin.auditActorSystem')
  if (row.actor === 'unknown') return translate(locale, 'admin.auditActorUnknown')
  if (row.actorName) return row.actorName
  return shortId(row.actor)
}

const SUMMARY_SKIP: Record<string, true> = {
  application: true,
  applicationId: true,
  application_slug: true,
  username: true,
  actor: true,
  sessionId: true,
}

/** One-line table summary: the first few meaningful details, humanised. */
export function auditSummary(row: AuditRow, locale: Locale): string {
  const parts: string[] = []
  for (const [key, value] of Object.entries(row.details ?? {})) {
    if (SUMMARY_SKIP[key] || value === null || value === undefined || value === '') continue
    parts.push(`${detailLabel(key, locale)}: ${displayValue(value, locale)}`)
    if (parts.length === 3) break
  }
  return parts.length > 0 ? parts.join(' · ') : translate(locale, 'admin.auditNoDetails')
}

export function utcLabel(occurredAt: string): string {
  const date = new Date(occurredAt)
  if (Number.isNaN(date.getTime())) return occurredAt
  return `${date.toISOString().replace('T', ' ').slice(0, 19)} UTC`
}
