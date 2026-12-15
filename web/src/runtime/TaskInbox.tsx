// #177: the Task Inbox as a component, so a Page can place it later (#103, ADR-0036).
// It lists the caller's tasks from GET /api/tasks, with the state filter and the server's
// pagination cap (take 50, skip 0), and lets a role holder claim a queued task.
import { useCallback, useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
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
}

export default function TaskInbox({ applicationId, onOpenTask, onOpenRecord, now = new Date() }: TaskInboxProps) {
  const { locale, t } = useLocale()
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

  useEffect(() => { void load() }, [load])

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
    <Card>
      <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-4">
        <CardTitle>
          <h2 id="task-inbox-title" className="text-xl font-semibold tracking-tight">{t('runtime.tasksTitle')}</h2>
        </CardTitle>
        <label className="inline-flex items-center gap-2 text-sm font-medium">
          <span>{t('runtime.filterState')}</span>
          <select
            value={state}
            onChange={(event) => setState(event.target.value)}
            className="h-9 rounded-md border border-input bg-background px-2 text-sm outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50"
          >
            <option value="">{t('runtime.allStates')}</option>
            {TASK_STATES.map((value) => (
              <option key={value} value={value}>{t(`runtime.state.${value}` as StringKey)}</option>
            ))}
          </select>
        </label>
      </CardHeader>
      <CardContent className="space-y-4">
        {message && (
          <Alert variant="destructive">
            <AlertDescription role="status" aria-live="polite">{t(message)}</AlertDescription>
          </Alert>
        )}
        {tasks === null && (
          <div role="status" aria-label={t('common.loading')} className="space-y-3">
            <Skeleton className="h-10 w-full" />
            <Skeleton className="h-10 w-full" />
          </div>
        )}
        {tasks !== null && tasks.length === 0 && (
          <p className="py-6 text-center text-sm text-muted-foreground">{t('runtime.noTasks')}</p>
        )}
        {tasks !== null && tasks.length > 0 && (
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>{t('runtime.taskTitle')}</TableHead>
                <TableHead>{t('runtime.filterState')}</TableHead>
                <TableHead>{t('record.title')}</TableHead>
                <TableHead>{t('runtime.dueAt')}</TableHead>
                <TableHead>{t('runtime.claim')}</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {tasks.map((task) => {
                const label = taskStateKey(task.state)
                const href = `/tasks/${encodeURIComponent(task.id)}${applicationId ? `?applicationId=${encodeURIComponent(applicationId)}` : ''}`
                const recordEntity = task.entity
                const recordId = task.recordId
                return (
                  <TableRow key={task.id}>
                    <TableCell>
                      {task.state === 'Queued' ? (
                        // Not readable until claimed (the server answers 404), so no link yet.
                        <span className="font-medium">{task.name}</span>
                      ) : (
                        <a
                          className="font-medium text-primary underline-offset-4 hover:underline"
                          href={href}
                          onClick={(event) => {
                            event.preventDefault()
                            onOpenTask(task.id)
                          }}
                        >{task.name}</a>
                      )}
                      {task.onBehalfOf && (
                        <span className="text-muted-foreground"> · {t('runtime.onBehalfOf')} {task.onBehalfOf}</span>
                      )}
                    </TableCell>
                    <TableCell><Badge variant="secondary">{label ? t(label) : task.state}</Badge></TableCell>
                    <TableCell>
                      {applicationId && onOpenRecord && recordEntity && recordId && (
                        <a
                          className="font-medium text-primary underline-offset-4 hover:underline"
                          href={`/records/${encodeURIComponent(recordEntity)}/${encodeURIComponent(recordId)}`}
                          onClick={(event) => {
                            event.preventDefault()
                            onOpenRecord(recordEntity, recordId)
                          }}
                        >{t('record.title')}</a>
                      )}
                    </TableCell>
                    <TableCell>
                      <div className="flex flex-wrap items-center gap-2">
                        {task.dueAt && (
                          <time dateTime={task.dueAt}>{new Date(task.dueAt).toLocaleString(locale)}</time>
                        )}
                        {isOverdue(task, now) && (
                          <Badge variant="destructive">{t('runtime.overdue')}</Badge>
                        )}
                      </div>
                    </TableCell>
                    <TableCell>
                      {task.state === 'Queued' && (
                        <Button size="sm" disabled={claiming === task.id} onClick={() => void claim(task)}>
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
      </CardContent>
    </Card>
  )
}
