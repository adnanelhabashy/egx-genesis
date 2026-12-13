// The Record page (#239): a Business Record's readable fields and its completed steps. The
// API strips unreadable fields and checks the record's read permission and Partner scope
// before it reads any event, so a 404 hides both the fields and the history.
import { useEffect, useState } from 'react'
import { formatDate } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'

export type RecordPageProps = {
  entity: string
  id: string
  lang: 'en' | 'ar'
}

export interface RecordData {
  id: string
  entity: string
  data: Record<string, unknown>
  revision: number
  dataModelVersion: number
}

export interface RecordHistoryEntry {
  at: string
  step: string
  actor: string | null
  outcome: string | null
}

// A Localised Text value is one object holding both languages (ADR-0038).
function localised(value: unknown, lang: 'en' | 'ar'): string | null {
  if (typeof value !== 'object' || value === null) return null
  if (!('ar' in value) && !('en' in value)) return null
  const ar = 'ar' in value && typeof value.ar === 'string' ? value.ar : null
  const en = 'en' in value && typeof value.en === 'string' ? value.en : null
  return lang === 'ar' ? (ar ?? en) : (en ?? ar)
}

function display(value: unknown, lang: 'en' | 'ar'): string {
  const text = localised(value, lang)
  if (text !== null) return text
  if (value === null || value === undefined) return ''
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}

export default function RecordPage({ entity, id, lang }: RecordPageProps) {
  const { t } = useLocale()
  const [record, setRecord] = useState<RecordData | null>(null)
  const [entries, setEntries] = useState<RecordHistoryEntry[] | null>(null)
  const [message, setMessage] = useState<StringKey | null>('record.loading')

  useEffect(() => {
    let active = true
    void (async () => {
      const base = `/api/records/${encodeURIComponent(entity)}/${encodeURIComponent(id)}`
      try {
        const [recordResponse, historyResponse] = await Promise.all([
          fetch(base, { credentials: 'same-origin' }),
          fetch(`${base}/history`, { credentials: 'same-origin' }),
        ])
        if (!active) return
        if (recordResponse.status === 404 || historyResponse.status === 404) {
          setMessage('record.notAvailable')
          return
        }
        if (!recordResponse.ok || !historyResponse.ok) {
          setMessage('record.error')
          return
        }
        setRecord((await recordResponse.json()) as RecordData)
        // The endpoint's contract: { entries: [...] } (#239).
        const historyBody = (await historyResponse.json()) as { entries: RecordHistoryEntry[] }
        setEntries(historyBody.entries)
        setMessage(null)
      } catch {
        if (active) setMessage('record.error')
      }
    })()
    return () => { active = false }
  }, [entity, id])

  return (
    <main className="egx-page" dir={lang === 'ar' ? 'rtl' : 'ltr'}>
      <h1>{t('record.title')}</h1>
      {message && <p role="status" aria-live="polite">{t(message)}</p>}
      {record && entries && (
        <>
          <dl>
            {Object.entries(record.data).map(([field, value]) => (
              <div key={field}>
                <dt>{field}</dt>
                <dd dir="auto">{display(value, lang)}</dd>
              </div>
            ))}
          </dl>
          {entries.length === 0 ? <p>{t('record.emptyHistory')}</p> : (
            <table>
              <thead>
                <tr>
                  <th scope="col">{t('record.history.step')}</th>
                  <th scope="col">{t('record.history.actor')}</th>
                  <th scope="col">{t('record.history.outcome')}</th>
                  <th scope="col">{t('record.history.at')}</th>
                </tr>
              </thead>
              <tbody>
                {entries.map((entry, index) => (
                  <tr key={`${entry.at}-${index}`}>
                    <td>{entry.step}</td>
                    <td dir="auto">{entry.actor ?? '—'}</td>
                    <td>{entry.outcome ?? '—'}</td>
                    <td><time dateTime={entry.at}>{formatDate(lang, entry.at)}</time></td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </>
      )}
    </main>
  )
}
