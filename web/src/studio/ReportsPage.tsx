import { useCallback, useEffect, useRef, useState } from 'react'
import { CopyIcon, EyeIcon, FileTextIcon, PlusIcon, Trash2Icon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as localeDir, type StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '../ui/components/dialog'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { DeleteDraftDialog } from './DeleteDraftDialog'
import ReportWizard from './ReportWizard'

export interface ReportSummary {
  key: string
  title: string
  view: string
  roles: string[]
  state: 'draft' | 'inReview' | 'published'
  draftRevision: number
  activeVersion: number | null
}

export interface ReportsPageProps {
  application: string
  canCreate?: boolean
  onOpen: (key: string) => void
}

export default function ReportsPage({ application, canCreate = true, onOpen }: ReportsPageProps) {
  const { t } = useLocale()
  const [reports, setReports] = useState<ReportSummary[] | null>(null)
  const [error, setError] = useState<StringKey | null>(null)
  const [wizardOpen, setWizardOpen] = useState(false)
  const [pendingDelete, setPendingDelete] = useState<ReportSummary | null>(null)
  const [busy, setBusy] = useState(false)
  const [preview, setPreview] = useState<{ key: string; url: string | null; failed: boolean } | null>(null)
  const deleteTriggerRef = useRef<HTMLButtonElement | null>(null)

  const load = useCallback(async () => {
    try {
      const response = await fetch(`/api/design/applications/${encodeURIComponent(application)}/reports`, {
        credentials: 'same-origin',
      })
      if (!response.ok) {
        setError('studio.reportLoadFailed')
        return
      }
      const body = await response.json() as { reports?: ReportSummary[] }
      setReports(Array.isArray(body.reports) ? body.reports : [])
      setError(null)
    } catch {
      setError('studio.reportLoadFailed')
    }
  }, [application])

  useEffect(() => {
    setReports(null)
    void load()
  }, [load])

  useEffect(() => () => {
    if (preview?.url) URL.revokeObjectURL(preview.url)
  }, [preview?.url])

  async function duplicate(report: ReportSummary) {
    setBusy(true)
    setError(null)
    try {
      let copyKey = `${report.key}-copy`
      let suffix = 2
      const existing = new Set(reports?.map((item) => item.key) ?? [])
      while (existing.has(copyKey) && suffix < 100) copyKey = `${report.key}-copy-${suffix++}`
      const response = await fetch(
        `/api/design/applications/${encodeURIComponent(application)}/reports/${encodeURIComponent(report.key)}/duplicate`,
        {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
          body: JSON.stringify({ key: copyKey }),
        },
      )
      if (!response.ok) {
        setError('studio.reportActionFailed')
        return
      }
      await load()
    } catch {
      setError('studio.reportActionFailed')
    } finally {
      setBusy(false)
    }
  }

  async function deleteDraft() {
    if (!pendingDelete) return
    setBusy(true)
    setError(null)
    try {
      const response = await fetch(
        `/api/design/applications/${encodeURIComponent(application)}/definitions/Report/${encodeURIComponent(pendingDelete.key)}`,
        {
          method: 'DELETE',
          credentials: 'same-origin',
          headers: { 'X-CSRF-Token': await csrfToken() },
        },
      )
      if (!response.ok) {
        setError('studio.reportActionFailed')
        return
      }
      setPendingDelete(null)
      await load()
    } catch {
      setError('studio.reportActionFailed')
    } finally {
      setBusy(false)
    }
  }

  async function openPreview(report: ReportSummary) {
    setPreview({ key: report.key, url: null, failed: false })
    try {
      const response = await fetch(
        `/api/design/applications/${encodeURIComponent(application)}/reports/${encodeURIComponent(report.key)}/preview`,
        {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
          body: JSON.stringify({ format: 'pdf' }),
        },
      )
      if (!response.ok) {
        setPreview({ key: report.key, url: null, failed: true })
        return
      }
      const blob = await response.blob()
      setPreview({ key: report.key, url: URL.createObjectURL(blob), failed: false })
    } catch {
      setPreview({ key: report.key, url: null, failed: true })
    }
  }

  const stateLabel: Record<ReportSummary['state'], { key: StringKey; tone: 'neutral' | 'warning' | 'success' }> = {
    draft: { key: 'studio.reportState.draft', tone: 'neutral' },
    inReview: { key: 'studio.reportState.inReview', tone: 'warning' },
    published: { key: 'studio.reportState.published', tone: 'success' },
  }

  return (
    <div className="space-y-6">
      <PageHeader
        title={t('studio.reports')}
        description={t('studio.reportsDescription')}
        actions={canCreate ? (
          <Button type="button" onClick={() => setWizardOpen(true)}>
            <PlusIcon className="size-4" aria-hidden="true" />
            <span>{t('studio.newReport')}</span>
          </Button>
        ) : undefined}
      />

      {error && (
        <Alert variant="destructive">
          <AlertDescription role="alert">{t(error)}</AlertDescription>
        </Alert>
      )}

      {reports === null && !error ? (
        <div role="status" aria-label={t('common.loading')} className="space-y-3">
          <Skeleton className="h-12 w-full" />
          <Skeleton className="h-12 w-full" />
        </div>
      ) : reports?.length === 0 ? (
        <EmptyState
          icon={<FileTextIcon className="size-6" aria-hidden="true" />}
          title={t('studio.noReports')}
          description={t('studio.noReportsHint')}
          action={canCreate ? (
            <Button type="button" variant="outline" onClick={() => setWizardOpen(true)}>
              <PlusIcon className="size-4" aria-hidden="true" />
              <span>{t('studio.newReport')}</span>
            </Button>
          ) : undefined}
        />
      ) : reports ? (
        <Card>
          <CardContent className="pt-6">
            <Table>
              <TableHeader>
                <TableRow>
                  <TableHead>{t('studio.reportName')}</TableHead>
                  <TableHead>{t('studio.reportView')}</TableHead>
                  <TableHead>{t('studio.status')}</TableHead>
                  <TableHead>{t('studio.reportRoles')}</TableHead>
                  <TableHead className="text-end">{t('studio.actions')}</TableHead>
                </TableRow>
              </TableHeader>
              <TableBody>
                {reports.map((report) => {
                  const state = stateLabel[report.state] ?? stateLabel.draft
                  return (
                    <TableRow key={report.key}>
                      <TableCell>
                        <button
                          type="button"
                          onClick={() => onOpen(report.key)}
                          className="text-start font-medium text-primary underline-offset-4 hover:underline focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                        >
                          {report.title}
                        </button>
                        <span className="block text-xs text-muted-foreground" dir={localeDir('en')}>{report.key}</span>
                      </TableCell>
                      <TableCell>{report.view}</TableCell>
                      <TableCell>
                        <StatusBadge tone={state.tone}>{t(state.key)}</StatusBadge>
                      </TableCell>
                      <TableCell>
                        <div className="flex flex-wrap gap-1">
                          {report.roles.map((role) => <Badge key={role} variant="outline">{role}</Badge>)}
                        </div>
                      </TableCell>
                      <TableCell className="text-end">
                        <div className="flex flex-wrap justify-end gap-1.5">
                          <Button type="button" size="sm" variant="outline" onClick={() => onOpen(report.key)}>
                            {t('studio.reportOpen')}
                          </Button>
                          <Button
                            type="button"
                            size="sm"
                            variant="outline"
                            aria-label={`${t('runtime.reportPreview')}: ${report.title}`}
                            onClick={() => void openPreview(report)}
                          >
                            <EyeIcon className="size-4" aria-hidden="true" />
                            <span>{t('runtime.reportPreview')}</span>
                          </Button>
                          <Button
                            type="button"
                            size="sm"
                            variant="outline"
                            aria-label={`${t('studio.reportDuplicate')}: ${report.title}`}
                            disabled={busy}
                            onClick={() => void duplicate(report)}
                          >
                            <CopyIcon className="size-4" aria-hidden="true" />
                            <span>{t('studio.reportDuplicate')}</span>
                          </Button>
                          <Button
                            ref={deleteTriggerRef}
                            type="button"
                            size="sm"
                            variant="destructive"
                            aria-label={`${t('studio.deleteDraft')}: ${report.title}`}
                            onClick={() => setPendingDelete(report)}
                          >
                            <Trash2Icon className="size-4" aria-hidden="true" />
                            <span>{t('studio.deleteDraft')}</span>
                          </Button>
                        </div>
                      </TableCell>
                    </TableRow>
                  )
                })}
              </TableBody>
            </Table>
          </CardContent>
        </Card>
      ) : null}

      <ReportWizard
        application={application}
        open={wizardOpen}
        onOpenChange={setWizardOpen}
        onCreated={(key) => onOpen(key)}
      />

      <Dialog open={preview !== null} onOpenChange={(open) => { if (!open) setPreview(null) }}>
        <DialogContent className="sm:max-w-4xl">
          <DialogHeader>
            <DialogTitle>{t('studio.reportPreviewTitle')} · {preview?.key}</DialogTitle>
            <DialogDescription>{t('studio.reportsDescription')}</DialogDescription>
          </DialogHeader>
          {preview?.failed ? (
            <Alert variant="destructive">
              <AlertDescription role="alert">{t('studio.reportPreviewFailed')}</AlertDescription>
            </Alert>
          ) : preview?.url ? (
            <iframe title={t('studio.reportPreviewTitle')} src={preview.url} className="h-[70vh] w-full rounded-lg border border-border" />
          ) : (
            <div role="status" aria-label={t('common.loading')} className="space-y-3">
              <Skeleton className="h-64 w-full" />
            </div>
          )}
        </DialogContent>
      </Dialog>

      <DeleteDraftDialog
        open={pendingDelete !== null}
        mode="delete"
        definitionLabel={pendingDelete ? `${pendingDelete.title} · ${pendingDelete.key}` : undefined}
        busy={busy}
        triggerRef={deleteTriggerRef}
        onOpenChange={(open) => { if (!open && !busy) setPendingDelete(null) }}
        onConfirm={() => void deleteDraft()}
      />
    </div>
  )
}
