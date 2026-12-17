import { expect, test } from 'vitest'
import { formatDate } from '../../i18n/format'
import {
  actorLabel,
  auditSummary,
  detailLabel,
  displayValue,
  humanizeKey,
  isIsoDateTime,
  shortId,
  utcLabel,
  type AuditRow,
} from './auditFormat'

const row: AuditRow = {
  seq: 419,
  occurredAt: '2026-12-11T09:15:00Z',
  eventType: 'definition.draft_saved',
  actor: '3f1c2b9e-0000-0000-0000-000000000001',
  actorName: 'Sara Adel',
  details: { application: '11111111-1111-1111-1111-111111111111', kind: 'Form', key: 'main', revision: '3' },
}

test('Humanise_event_and_detail_names', () => {
  expect(humanizeKey('definition.draft_saved')).toBe('Definition draft saved')
  expect(humanizeKey('record.updated')).toBe('Record updated')
  expect(humanizeKey('applicationId')).toBe('Application id')
  expect(humanizeKey('elsa_studio_uri')).toBe('Elsa studio uri')
  expect(humanizeKey('draft.savedAt')).toBe('Draft saved at')
})

test('Detail_labels_use_the_Arabic_map_and_fall_back_to_spaced_form', () => {
  expect(detailLabel('revision', 'en')).toBe('Revision')
  expect(detailLabel('revision', 'ar')).toBe('المراجعة')
  expect(detailLabel('custom-field', 'en')).toBe('Custom field')
  expect(detailLabel('custom-field', 'ar')).toBe('Custom field')
})

test('Friendly_values_format_dates_ids_and_booleans', () => {
  expect(shortId('3f1c2b9e-0000-0000-0000-000000000001')).toBe('3f1c2b9e…')
  expect(displayValue('3f1c2b9e-0000-0000-0000-000000000001', 'en')).toBe('3f1c2b9e…')
  expect(displayValue('True', 'en')).toBe('Yes')
  expect(displayValue('false', 'ar')).toBe('لا')
  expect(isIsoDateTime('2026-12-11T09:15:00Z')).toBe(true)
  expect(displayValue('2026-12-11T09:15:00Z', 'en')).toBe(formatDate('en', '2026-12-11T09:15:00Z'))
  expect(utcLabel('2026-12-11T09:15:00Z')).toBe('2026-12-11 09:15:00 UTC')
})

test('Values_render_nested_objects_and_lists_without_json', () => {
  const nested = displayValue({ scopes: ['records:read', 'records:write'], approved: true }, 'en')
  expect(nested).toContain('Scopes: records:read · records:write')
  expect(nested).toContain('Approved: Yes')
  expect(nested).not.toMatch(/[{}"]/)
})

test('Summary_is_one_line_plain_text_without_braces', () => {
  const summary = auditSummary(row, 'en')
  expect(summary).toBe('Kind: Form · Key: main · Revision: 3')
  expect(summary).not.toMatch(/[{}"]/)
  expect(auditSummary({ ...row, details: {} }, 'en')).toBe('No further details')
})

test('Actor_label_prefers_the_resolved_name_and_falls_back_to_short_id', () => {
  expect(actorLabel(row, 'en')).toBe('Sara Adel')
  expect(actorLabel({ ...row, actorName: null }, 'en')).toBe('3f1c2b9e…')
  expect(actorLabel({ ...row, actor: 'system' }, 'en')).toBe('System')
  expect(actorLabel({ ...row, actor: 'system' }, 'ar')).toBe('النظام')
})
