// #85: Partner "My Disclosures" list and immutable Receipt dialog. Mounted at "/" when
// partnerMode is "partner", reading only the caller's Partner-scoped Disclosures from
// GET /api/records/disclosure/mine.
import { useEffect, useState } from 'react'
import { formatDate } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'
import { StatusBadge, type SemanticStatusKind } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'

export type DisclosureRow = {
  id: string
  reference: string
  title: string
  submittedAt: string // ISO 8601 UTC
  status: string
  receipt: { submissionNo: number; submittedAt: string; contentHash: string } | null
  returnNote: string | null
}
export type MyDisclosuresProps = Record<string, never>
export type DisclosureReceiptProps = { disclosure: DisclosureRow; onClose: () => void }

const PAGE_SIZE = 10
const MAX_SKIP = 25

function statusTone(status: string): SemanticStatusKind {
  switch (status) {
    case 'Accepted':
    case 'Approved':
      return 'success'
    case 'Returned':
      return 'warning'
    case 'Rejected':
      return 'destructive'
    case 'Submitted':
      return 'info'
    default:
      return 'neutral'
  }
}

export function DisclosureReceipt({ disclosure, onClose }: DisclosureReceiptProps) {
  const { t, locale } = useLocale()
  const receipt = disclosure.receipt

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose() }}>
      <DialogContent showCloseButton={false}>
        <DialogHeader>
          <DialogTitle>{t('disclosures.receiptTitle')}</DialogTitle>
          <DialogDescription>{disclosure.title}</DialogDescription>
        </DialogHeader>
        <dl className="space-y-3 text-sm">
          <div>
            <dt className="text-xs font-medium text-muted-foreground">{t('disclosures.reference')}</dt>
            <dd className="font-medium text-foreground">{disclosure.reference}</dd>
          </div>
          {receipt && (
            <>
              <div>
                <dt className="text-xs font-medium text-muted-foreground">{t('disclosures.submissionNo')}</dt>
                <dd className="egx-tabular font-medium text-foreground">#{receipt.submissionNo}</dd>
              </div>
              <div>
                <dt className="text-xs font-medium text-muted-foreground">{t('disclosures.submitted')}</dt>
                <dd className="egx-tabular text-foreground">
                  <time dateTime={receipt.submittedAt}>{formatDate(locale, receipt.submittedAt)}</time>
                </dd>
              </div>
              <div>
                <dt className="text-xs font-medium text-muted-foreground">{t('disclosures.contentHash')}</dt>
                <dd>
                  <code dir="auto" className="block break-all text-xs text-muted-foreground">
                    {receipt.contentHash}
                  </code>
                </dd>
              </div>
            </>
          )}
          {disclosure.returnNote && (
            <div>
              <dt className="text-xs font-medium text-muted-foreground">{t('disclosures.returnNote')}</dt>
              <dd className="text-foreground">{disclosure.returnNote}</dd>
            </div>
          )}
        </dl>
        <DialogFooter>
          <Button type="button" variant="outline" onClick={onClose}>
            {t('disclosures.close')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  )
}

export function MyDisclosures(_props: MyDisclosuresProps) {
  const { t, locale } = useLocale()
  const [items, setItems] = useState<DisclosureRow[] | null>(null)
  const [skip, setSkip] = useState(0)
  const [hasMore, setHasMore] = useState(false)
  const [loadingMore, setLoadingMore] = useState(false)
  const [errorStatus, setErrorStatus] = useState<number | null>(null)
  const [selected, setSelected] = useState<DisclosureRow | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(`/api/records/disclosure/mine?take=${PAGE_SIZE}&skip=${skip}`, {
          credentials: 'same-origin',
        })
        if (!active) return
        if (!response.ok) {
          setErrorStatus(response.status)
          return
        }
        const body = (await response.json()) as { items?: DisclosureRow[] }
        if (!active) return
        const page = Array.isArray(body.items) ? body.items : []
        setErrorStatus(null)
        setItems((current) => {
          if (skip === 0 || !current) return page
          const seen = new Set(current.map((row) => row.id))
          return [...current, ...page.filter((row) => !seen.has(row.id))]
        })
        setHasMore(page.length === PAGE_SIZE && skip + PAGE_SIZE < MAX_SKIP)
      } catch {
        if (active) setErrorStatus(500)
      } finally {
        if (active) setLoadingMore(false)
      }
    })()
    return () => { active = false }
  }, [skip])

  const body = () => {
    if (errorStatus !== null && items === null) {
      return (
        <p role="alert" className="text-sm text-destructive">
          {t('disclosures.loadFailed').replace('{status}', String(errorStatus))}
        </p>
      )
    }
    if (items === null) {
      return <p role="status" className="text-sm text-muted-foreground">{t('common.loading')}</p>
    }
    if (items.length === 0) {
      return <p className="text-sm text-muted-foreground">{t('disclosures.empty')}</p>
    }
    return (
      <div className="space-y-4">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('disclosures.reference')}</TableHead>
              <TableHead>{t('disclosures.docTitle')}</TableHead>
              <TableHead>{t('disclosures.submitted')}</TableHead>
              <TableHead>{t('disclosures.status')}</TableHead>
              <TableHead>{t('disclosures.receipt')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {items.map((row) => (
              <TableRow key={row.id}>
                <TableCell>
                  <a
                    href={`/records/Disclosure/${encodeURIComponent(row.id)}`}
                    className="font-medium text-primary underline-offset-4 hover:underline"
                  >
                    {row.reference}
                  </a>
                </TableCell>
                <TableCell>{row.title}</TableCell>
                <TableCell className="egx-tabular">
                  {row.submittedAt
                    ? <time dateTime={row.submittedAt}>{formatDate(locale, row.submittedAt)}</time>
                    : '—'}
                </TableCell>
                <TableCell>
                  <StatusBadge tone={statusTone(row.status)}>{row.status}</StatusBadge>
                </TableCell>
                <TableCell>
                  {row.receipt ? (
                    <Button
                      type="button"
                      variant="outline"
                      size="sm"
                      aria-label={`${t('disclosures.receipt')} #${row.receipt.submissionNo} — ${row.reference}`}
                      onClick={() => setSelected(row)}
                    >
                      {t('disclosures.receipt')} #{row.receipt.submissionNo}
                    </Button>
                  ) : '—'}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
        {hasMore && (
          <div>
            <Button
              type="button"
              variant="outline"
              disabled={loadingMore}
              onClick={() => {
                const nextSkip = skip + PAGE_SIZE
                if (nextSkip < MAX_SKIP) {
                  setLoadingMore(true)
                  setSkip(nextSkip)
                }
              }}
            >
              {t('disclosures.loadMore')}
            </Button>
          </div>
        )}
      </div>
    )
  }

  return (
    <Card>
      <CardHeader className="border-b border-border pb-3">
        <CardTitle className="text-base font-semibold">{t('disclosures.title')}</CardTitle>
      </CardHeader>
      <CardContent className="pt-5">
        {body()}
      </CardContent>
      {selected && (
        <DisclosureReceipt disclosure={selected} onClose={() => setSelected(null)} />
      )}
    </Card>
  )
}

export default MyDisclosures
