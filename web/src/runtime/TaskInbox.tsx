// #177: the Task Inbox as a component, so a Page can place it later (#103, ADR-0036).
// It lists the caller's tasks from GET /api/tasks, with the state filter and the server's
// pagination cap (take 50, skip 0), and lets a role holder claim a queued task.
import { useCallback, useEffect, useId, useState } from 'react'
import { AlertTriangleIcon, ExternalLinkIcon, InboxIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge, taskStateTone } from '../ui/components/status-badge'
import {
  Table,
  TableBody,
  TableCell,
  TableHead,
  TableHeader,
  TableRow,
} from '../ui/components/table'
import { TASK_STATES, taskStateKey } from './taskState'

export interface HumanTaskInfo {
  id: string
  applicationId: string
  name: string
  revision: number
  state: string
  assignmentRule: string
  assigneeId: string | null
  assignmentRole: string | null
  claimedBy: string | null
  onBehalfOf: string | null
  recordId?: string | null
  entity?: string | null
  /** #83: the Due Time as UTC ISO-8601, or null when the step configures none. */
  dueAt: string | null
}

/** #83: an open task whose Due Time has passed. Completed and cancelled tasks never badge. */
export function isOverdue(task: { dueAt: string | null; state: string }, now: Date): boolean {
  return task.dueAt !== null && task.state !== 'Completed' && new Date(task.dueAt) < now
}

export interface TaskInboxProps {
  /** Present on an Application host; absent on the platform host. */
  applicationId?: string
  onOpenTask: (id: string) => void
  /** #239: the Record page is Application-scoped, so the link exists only on its host. */
  onOpenRecord?: (entity: string, id: string) => void
  /** #83: the clock the overdue badge reads; tests pass a fixed instant. */
  now?: Date
  /** A change loads the tasks again (#530). */
  refreshKey?: number
}

export default function TaskInbox({ applicationId, onOpenTask, onOpenRecord, now = new Date(), refreshKey }: TaskInboxProps) {
  const { locale, t } = useLocale()
  const titleId = useId()
  const [tasks, setTasks] = useState<HumanTaskInfo[] | null>(null)
  const [state, setState] = useState('')
  const [message, setMessage] = useState<StringKey | null>(null)
  const [claiming, setClaiming] = useState<string | null>(null)

  const load = useCallback(async () => {
    const query = new URLSearchParams({ take: '50', skip: '0' })
    if (state) query.set('state', state)
    try {
      const response = await fetch(`/api/tasks?${query}`, { credentials: 'same-origin' })
      if (response.status === 401) {
        setMessage('runtime.signIn')
        return
      }
      if (!response.ok) {
        setMessage('runtime.tasksLoadFailed')
        return
      }
      setMessage(null)
      setTasks((await response.json()) as HumanTaskInfo[])
    } catch {
      setMessage('runtime.tasksLoadFailed')
    }
  }, [state])

  useEffect(() => { void load() }, [load, refreshKey])

  const claim = async (task: HumanTaskInfo) => {
    setClaiming(task.id)
    setMessage(null)
    try {
      const response = await fetch(`/api/tasks/${encodeURIComponent(task.id)}/claim`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ applicationId: task.applicationId, revision: task.revision }),
      })
      if (response.status === 409) {
        await load()
        setMessage('runtime.claimConflict')
      } else if (response.status === 403) {
        setMessage('runtime.notAllowed')
      } else if (!response.ok) {
        setMessage('runtime.tasksLoadFailed')
      } else {
        await load()
        // A claimed task is readable by its claimant, so take them straight to it.
        onOpenTask(task.id)
      }
    } catch {
      setMessage('runtime.tasksLoadFailed')
    } finally {
      setClaiming(null)
    }
  }

  if (message && tasks === null)
    return <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>

  return (
    <section aria-labelledby={titleId} className="space-y-6">
      <PageHeader
        headingId={titleId}
        eyebrow={t('runtime.nav.workspace')}
        title={t('runtime.tasksTitle')}
        description={t('runtime.tasksSummaryHint')}
        actions={(
          <div className="flex flex-wrap items-center gap-2">
            {tasks !== null && (
              <Badge variant="outline" className="egx-tabular h-10 px-3 text-xs font-semibold">
                {tasks.length}
              </Badge>
            )}
            <label className="inline-flex items-center gap-2 text-sm font-medium">
              <span className="text-muted-foreground">{t('runtime.filterState')}</span>
              <select
                value={state}
                onChange={(event) => setState(event.target.value)}
                className="h-10 rounded-lg border border-[var(--control-border)] bg-[var(--input-bg)] px-3 text-sm text-foreground shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 hover:border-ring/60 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)] max-md:min-h-11"
              >
                <option value="">{t('runtime.allStates')}</option>
                {TASK_STATES.map((value) => (
                  <option key={value} value={value}>{t(`runtime.state.${value}` as StringKey)}</option>
                ))}
              </select>
            </label>
          </div>
        )}
      />

      {message && (
        <Alert variant="destructive">
          <AlertDescription role="status" aria-live="polite">{t(message)}</AlertDescription>
        </Alert>
      )}

      {tasks === null && (
        <Card>
          <CardContent className="space-y-3 pt-6" role="status" aria-label={t('common.loading')}>
            <Skeleton className="h-10 w-full" />
            <Skeleton className="h-10 w-full" />
            <Skeleton className="h-10 w-4/5" />
          </CardContent>
        </Card>
      )}

      {tasks !== null && tasks.length === 0 && (
        <EmptyState
          icon={<InboxIcon className="size-6" aria-hidden="true" />}
          title={t('runtime.noTasks')}
          description={t('runtime.noTasksHint')}
        />
      )}

      {tasks !== null && tasks.length > 0 && (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{t('runtime.taskTitle')}</TableHead>
              <TableHead>{t('runtime.filterState')}</TableHead>
              <TableHead>{t('record.title')}</TableHead>
              <TableHead>{t('runtime.dueAt')}</TableHead>
              <TableHead className="text-end">{t('runtime.claim')}</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {tasks.map((task) => {
              const label = taskStateKey(task.state)
              const tone = taskStateTone(task.state)
              const href = `/tasks/${encodeURIComponent(task.id)}${applicationId ? `?applicationId=${encodeURIComponent(applicationId)}` : ''}`
              const recordEntity = task.entity
              const recordId = task.recordId
              const overdue = isOverdue(task, now)
              return (
                <TableRow key={task.id}>
                  <TableCell>
                    <div className="space-y-0.5">
                      {task.state === 'Queued' ? (
                        // Not readable until claimed (the server answers 404), so no link yet.
                        <span className="font-semibold text-foreground">{task.name}</span>
                      ) : (
                        <a
                          className="font-semibold text-primary underline-offset-4 hover:underline"
                          href={href}
                          onClick={(event) => {
                            event.preventDefault()
                            onOpenTask(task.id)
                          }}
                        >{task.name}</a>
                      )}
                      {task.onBehalfOf && (
                        <p className="text-xs text-muted-foreground">
                          · {t('runtime.onBehalfOf')} {task.onBehalfOf}
                        </p>
                      )}
                    </div>
                  </TableCell>
                  <TableCell>
                    <StatusBadge tone={tone.tone} icon={tone.icon}>
                      {label ? t(label) : task.state}
                    </StatusBadge>
                  </TableCell>
                  <TableCell>
                    {applicationId && onOpenRecord && recordEntity && recordId && (
                      <a
                        className="inline-flex items-center gap-1 font-medium text-primary underline-offset-4 hover:underline"
                        href={`/records/${encodeURIComponent(recordEntity)}/${encodeURIComponent(recordId)}`}
                        onClick={(event) => {
                          event.preventDefault()
                          onOpenRecord(recordEntity, recordId)
                        }}
                      >
                        <span>{t('record.title')}</span>
                        <ExternalLinkIcon className="size-3.5 shrink-0" aria-hidden="true" />
                      </a>
                    )}
                  </TableCell>
                  <TableCell>
                    <div className="flex flex-wrap items-center gap-2">
                      {task.dueAt && (
                        <time className="egx-tabular text-xs text-muted-foreground" dateTime={task.dueAt}>
                          {new Date(task.dueAt).toLocaleString(locale)}
                        </time>
                      )}
                      {overdue && (
                        <StatusBadge tone="destructive" icon={<AlertTriangleIcon className="size-3 shrink-0" aria-hidden="true" />}>
                          {t('runtime.overdue')}
                        </StatusBadge>
                      )}
                    </div>
                  </TableCell>
                  <TableCell className="text-end">
                    {task.state === 'Queued' && (
                      <Button
                        size="sm"
                        loading={claiming === task.id}
                        disabled={claiming === task.id}
                        onClick={() => void claim(task)}
                      >
                        {t('runtime.claim')}
                      </Button>
                    )}
                  </TableCell>
                </TableRow>
              )
            })}
          </TableBody>
        </Table>
      )}
    </section>
  )
}
