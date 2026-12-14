// #240: the Admin audit search and chain verification. The server filters, pages and
// authorises; this screen only renders what /api/admin/audit and /api/admin/audit/verify answer.
import { useCallback, useEffect, useState } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'

type AuditRow = { seq: number; occurredAt: string; eventType: string; actor: string;
  details: Record<string, string | null> }
type AuditPage = { items: AuditRow[]; nextBeforeSeq: number | null }
type ChainBreak = { seq: number; reason: string }

export default function AuditScreen() {
  const { t } = useLocale()
  const [page, setPage] = useState<AuditPage | null>(null)
  const [breaks, setBreaks] = useState<ChainBreak[] | null>(null)
  const [error, setError] = useState('')
  const [verifyError, setVerifyError] = useState('')
  const [loading, setLoading] = useState(true)
  // The query the current page came from: paging must not pick up unsubmitted form edits.
  const [applied, setApplied] = useState('take=50')
  const [forbidden, setForbidden] = useState(false)
  const [application, setApplication] = useState('')
  const [actor, setActor] = useState('')
  const [eventType, setEventType] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')

  const load = useCallback(async (query: string) => {
    setLoading(true)
    try {
      const response = await fetch(`/api/admin/audit?${query}`, { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) { setError(`${t('admin.auditFailed')} (${response.status})`); return }
      setError('')
      setPage(await response.json() as AuditPage)
    } catch {
      setError(t('admin.auditFailed'))
    } finally {
      setLoading(false)
    }
  }, [t])

  useEffect(() => { void load('take=50') }, [load])

  const search = (event: { preventDefault: () => void }) => {
    event.preventDefault()
    const query = new URLSearchParams({ take: '50' })
    if (application.trim()) query.set('application', application.trim())
    if (actor.trim()) query.set('actor', actor.trim())
    if (eventType.trim()) query.set('event', eventType.trim())
    // A picked local time is sent as the instant it names; the server filters in UTC.
    if (from) query.set('from', new Date(from).toISOString())
    if (to) query.set('to', new Date(to).toISOString())
    setApplied(query.toString())
    void load(query.toString())
  }

  // One page older, with the filters the current page was read with.
  const older = () => {
    if (!page?.nextBeforeSeq) return
    const query = new URLSearchParams(applied)
    query.set('before_seq', String(page.nextBeforeSeq))
    void load(query.toString())
  }

  const verify = async () => {
    setVerifyError('')
    try {
      const response = await fetch('/api/admin/audit/verify', { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) { setVerifyError(`${t('admin.auditVerifyFailed')} (${response.status})`); return }
      setBreaks(((await response.json()) as { breaks: ChainBreak[] }).breaks)
    } catch {
      setVerifyError(t('admin.auditVerifyFailed'))
    }
  }

  // The server refused: no filter form, no results, no verification.
  if (forbidden) return <p role="alert">{t('admin.auditForbidden')}</p>

  return (
    <section aria-labelledby="admin-audit-title">
      <h2 id="admin-audit-title">{t('admin.audit')}</h2>
      {error && <p role="alert">{error}</p>}

      <form onSubmit={event => void search(event)}>
        <label>{t('admin.auditApplication')}{' '}
          <input value={application} onChange={event => setApplication(event.target.value)} />
        </label>{' '}
        <label>{t('admin.auditActor')}{' '}
          <input value={actor} onChange={event => setActor(event.target.value)} />
        </label>{' '}
        <label>{t('admin.auditEvent')}{' '}
          <input value={eventType} onChange={event => setEventType(event.target.value)} />
        </label>{' '}
        <label>{t('admin.auditFrom')}{' '}
          <input type="datetime-local" value={from} onChange={event => setFrom(event.target.value)} />
        </label>{' '}
        <label>{t('admin.auditTo')}{' '}
          <input type="datetime-local" value={to} onChange={event => setTo(event.target.value)} />
        </label>{' '}
        <button type="submit">{t('admin.auditSearch')}</button>
      </form>

      {loading && <p role="status">{t('common.loading')}</p>}
      {!loading && page?.items.length === 0 && <p>{t('admin.auditEmpty')}</p>}
      {page && page.items.length > 0 && (
        <table>
          <thead>
            <tr>
              <th>{t('admin.auditSeq')}</th><th>{t('admin.auditWhen')}</th>
              <th>{t('admin.auditEvent')}</th><th>{t('admin.auditActor')}</th>
              <th>{t('admin.auditDetails')}</th>
            </tr>
          </thead>
          <tbody>
            {page.items.map(row => (
              <tr key={row.seq}>
                <td>{row.seq}</td>
                {/* Local time for the reader; the stored UTC value stays in dateTime. */}
                <td><time dateTime={row.occurredAt}>{new Date(row.occurredAt).toLocaleString()}</time></td>
                <td>{row.eventType}</td>
                <td>{row.actor}</td>
                <td>{JSON.stringify(row.details)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}

      {page && page.nextBeforeSeq != null && (
        <button type="button" onClick={older}>{t('admin.auditOlder')}</button>
      )}

      <button type="button" onClick={() => void verify()}>{t('admin.auditVerify')}</button>
      {verifyError && <p role="alert">{verifyError}</p>}
      {breaks?.length === 0 && <p role="status">{t('admin.auditIntact')}</p>}
      {breaks && breaks.length > 0 && (
        <ul role="alert">
          {breaks.map(chainBreak => (
            <li key={`${chainBreak.seq}:${chainBreak.reason}`}>
              {t('admin.auditBroken').replace('{seq}', String(chainBreak.seq))
                .replace('{reason}', chainBreak.reason)}
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}
