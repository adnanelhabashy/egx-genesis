// #177: the Task Inbox as a component, so a Page can place it later (#103, ADR-0036).
// It lists the caller's tasks from GET /api/tasks, with the state filter and the server's
// pagination cap (take 50, skip 0), and lets a role holder claim a queued task.
import { useCallback, useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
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
      }
    } catch {
      setMessage('runtime.tasksLoadFailed')
    } finally {
      setClaiming(null)
    }
  }

  if (message && tasks === null)
    return <p role="alert">{t(message)}</p>

  return (
    <section aria-labelledby="task-inbox-title">
      <h2 id="task-inbox-title">{t('runtime.tasksTitle')}</h2>
      <label>
        {t('runtime.filterState')}{' '}
        <select value={state} onChange={(event) => setState(event.target.value)}>
          <option value="">{t('runtime.allStates')}</option>
          {TASK_STATES.map((value) => (
            <option key={value} value={value}>{t(`runtime.state.${value}` as StringKey)}</option>
          ))}
        </select>
      </label>
      {message && <p role="status" aria-live="polite">{t(message)}</p>}
      {tasks !== null && tasks.length === 0 && <p>{t('runtime.noTasks')}</p>}
      {tasks !== null && tasks.length > 0 && (
        <table>
          <thead>
            <tr>
              <th scope="col">{t('runtime.taskTitle')}</th>
              <th scope="col">{t('runtime.filterState')}</th>
              <th scope="col">{t('record.title')}</th>
              <th scope="col">{t('runtime.dueAt')}</th>
              <th scope="col">{t('runtime.claim')}</th>
            </tr>
          </thead>
          <tbody>
            {tasks.map((task) => {
              const label = taskStateKey(task.state)
              const href = `/tasks/${encodeURIComponent(task.id)}${applicationId ? `?applicationId=${encodeURIComponent(applicationId)}` : ''}`
              const recordEntity = task.entity
              const recordId = task.recordId
              return (
                <tr key={task.id}>
                  <td>
                    <a href={href} onClick={(event) => {
                      event.preventDefault()
                      onOpenTask(task.id)
                    }}>{task.name}</a>
                    {task.onBehalfOf && (
                      <span> · {t('runtime.onBehalfOf')} {task.onBehalfOf}</span>
                    )}
                  </td>
                  <td>{label ? t(label) : task.state}</td>
                  <td>
                    {applicationId && onOpenRecord && recordEntity && recordId && (
                      <a
                        href={`/records/${encodeURIComponent(recordEntity)}/${encodeURIComponent(recordId)}`}
                        onClick={(event) => {
                          event.preventDefault()
                          onOpenRecord(recordEntity, recordId)
                        }}
                      >{t('record.title')}</a>
                    )}
                  </td>
                  <td>
                    {task.dueAt && (
                      <time dateTime={task.dueAt}>{new Date(task.dueAt).toLocaleString(locale)}</time>
                    )}
                    {isOverdue(task, now) && (
                      <> <span className="badge text-bg-danger">{t('runtime.overdue')}</span></>
                    )}
                  </td>
                  <td>
                    {task.state === 'Queued' && (
                      <button type="button" disabled={claiming === task.id} onClick={() => void claim(task)}>
                        {t('runtime.claim')}
                      </button>
                    )}
                  </td>
                </tr>
              )
            })}
          </tbody>
        </table>
      )}
    </section>
  )
}
