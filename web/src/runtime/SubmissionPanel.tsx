// The record page's Submissions (#241): every frozen snapshot with its Receipt and one download
// link per Attachment the server offers. The server decides what appears — a non-Clean
// Attachment is never sent — so the page renders only the links it receives.
import { useEffect, useState } from 'react'
import { formatDate } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'

type SubmissionSummary = {
  submissionNo: number
  submittedAt: string
  receipt: { receiptRef: string; contentSha256: string }
  attachments: { id: string; fileName: string; downloadUrl: string }[]
}

export interface SubmissionPanelProps {
  entity: string
  recordId: string
}

export default function SubmissionPanel({ entity, recordId }: SubmissionPanelProps) {
  const { t, locale } = useLocale()
  const [items, setItems] = useState<SubmissionSummary[] | null>(null)
  const [error, setError] = useState<number | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(
          `/api/records/${encodeURIComponent(entity)}/${encodeURIComponent(recordId)}/submissions`,
          { credentials: 'same-origin' })
        if (!active) return
        if (!response.ok) { setError(response.status); return }
        const body = await response.json() as { items?: SubmissionSummary[] }
        if (!active) return
        // A 200 without the contract's list is a server fault, never "No Submissions yet".
        if (!Array.isArray(body.items)) { setError(500); return }
        setItems(body.items)
      } catch {
        if (active) setError(500)
      }
    })()
    return () => { active = false }
  }, [entity, recordId])

  const content = () => {
    if (error === 401) {
      return (
        <a
          href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}
          className="text-sm text-primary underline-offset-4 hover:underline"
        >
          {t('common.signIn')}
        </a>
      )
    }
    if (error === 404) return <p className="text-sm text-muted-foreground">{t('record.submissions.notFound')}</p>
    if (error) {
      return (
        <p role="alert" className="text-sm text-muted-foreground">
          {t('record.submissions.loadFailed').replace('{status}', String(error))}
        </p>
      )
    }
    if (!items) return <p role="status" aria-live="polite" className="text-sm text-muted-foreground">{t('common.loading')}</p>
    if (items.length === 0) return <p className="text-sm text-muted-foreground">{t('record.submissions.empty')}</p>
    return (
      <ol className="space-y-4">
        {items.map((submission) => (
          <li key={submission.submissionNo} className="space-y-1">
            <p className="text-sm font-semibold">
              #{submission.submissionNo}{' '}
              <time
                dateTime={submission.submittedAt}
                className="egx-tabular text-xs font-normal text-muted-foreground"
              >
                {formatDate(locale, submission.submittedAt)}
              </time>
            </p>
            <p dir="auto" className="text-xs text-muted-foreground">{submission.receipt.receiptRef}</p>
            <code dir="auto" className="block break-all text-xs text-muted-foreground">
              {submission.receipt.contentSha256}
            </code>
            <ul className="space-y-1">
              {submission.attachments.map((attachment) => (
                <li key={attachment.id}>
                  <a
                    href={attachment.downloadUrl}
                    className="text-sm text-primary underline-offset-4 hover:underline"
                  >
                    {attachment.fileName}
                  </a>
                </li>
              ))}
            </ul>
          </li>
        ))}
      </ol>
    )
  }

  return (
    <Card>
      <CardHeader className="border-b border-border pb-3">
        <CardTitle className="text-base font-semibold">{t('record.submissions.title')}</CardTitle>
      </CardHeader>
      <CardContent className="pt-5">{content()}</CardContent>
    </Card>
  )
}
