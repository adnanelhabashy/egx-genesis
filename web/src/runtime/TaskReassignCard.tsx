import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { CheckIcon, SearchIcon, UserCogIcon, UsersIcon } from 'lucide-react'
import { useLocale } from '../i18n/LocaleProvider'
import { ChoiceSelect } from '../studio/ChoiceSelect'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Checkbox } from '../ui/components/checkbox'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { cn } from '../ui/lib/utils'
import { userInitials } from '../ui/userInitials'

export interface AssignableUser {
  id: string
  displayName: string
  username: string
  department: string | null
}

export interface AssignableResponse {
  taskRole: string | null
  roles: string[]
  role: string | null
  users: AssignableUser[]
}

export interface TaskReassignCardProps {
  taskId: string
  applicationId: string
  busy: boolean
  completed: boolean
  onReassign: (payload: { assigneeId?: string; assignmentRole?: string; reason: string }) => Promise<boolean>
}

export function TaskReassignCard({
  taskId,
  applicationId,
  busy,
  completed,
  onReassign,
}: TaskReassignCardProps) {
  const { t } = useLocale()
  const [roles, setRoles] = useState<string[]>([])
  const [selectedRole, setSelectedRole] = useState('')
  const [users, setUsers] = useState<AssignableUser[]>([])
  const [selectedUserId, setSelectedUserId] = useState('')
  const [assignWholeRole, setAssignWholeRole] = useState(false)
  const [searchQuery, setSearchQuery] = useState('')
  const [reason, setReason] = useState('')
  const [loading, setLoading] = useState(false)
  const [errorKey, setErrorKey] = useState<'runtime.reassignForbidden' | 'runtime.assignableLoadFailed' | null>(null)
  const optionRefs = useRef<(HTMLButtonElement | null)[]>([])

  const loadAssignable = async (role?: string, signal?: { cancelled: boolean }) => {
    if (!applicationId || completed) return
    setLoading(true)
    setErrorKey(null)
    try {
      const params = new URLSearchParams({ applicationId })
      if (role) params.set('role', role)
      const response = await fetch(
        `/api/tasks/${encodeURIComponent(taskId)}/assignable?${params.toString()}`,
        { credentials: 'same-origin' },
      )
      if (signal?.cancelled) return
      if (response.status === 403) {
        setErrorKey('runtime.reassignForbidden')
        return
      }
      if (!response.ok) {
        setErrorKey('runtime.assignableLoadFailed')
        return
      }
      const data = (await response.json()) as AssignableResponse
      if (signal?.cancelled) return
      const nextRoles = Array.isArray(data.roles) ? data.roles : []
      const nextRole = data.role ?? data.taskRole ?? nextRoles[0] ?? ''
      setRoles(nextRoles)
      setSelectedRole(nextRole)
      setUsers(Array.isArray(data.users) ? data.users : [])
    } catch {
      if (!signal?.cancelled) setErrorKey('runtime.assignableLoadFailed')
    } finally {
      if (!signal?.cancelled) setLoading(false)
    }
  }

  useEffect(() => {
    if (completed || !applicationId) return
    const signal = { cancelled: false }
    void loadAssignable(undefined, signal)
    return () => { signal.cancelled = true }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [taskId, applicationId, completed])

  const handleRoleChange = (nextRole: string) => {
    setSelectedRole(nextRole)
    setSelectedUserId('')
    setAssignWholeRole(false)
    setSearchQuery('')
    void loadAssignable(nextRole)
  }

  const filteredUsers = useMemo(() => {
    const query = searchQuery.trim().toLowerCase()
    if (!query) return users
    return users.filter((user) =>
      user.displayName.toLowerCase().includes(query)
      || user.username.toLowerCase().includes(query)
      || (user.department ?? '').toLowerCase().includes(query))
  }, [users, searchQuery])

  const selectedUser = useMemo(
    () => users.find((user) => user.id === selectedUserId) ?? null,
    [users, selectedUserId],
  )

  const handleOptionKeyDown = (index: number, event: KeyboardEvent<HTMLButtonElement>) => {
    if (filteredUsers.length === 0) return
    let nextIndex: number | null = null
    if (event.key === 'ArrowDown') nextIndex = (index + 1) % filteredUsers.length
    else if (event.key === 'ArrowUp') nextIndex = (index - 1 + filteredUsers.length) % filteredUsers.length
    else if (event.key === 'Home') nextIndex = 0
    else if (event.key === 'End') nextIndex = filteredUsers.length - 1
    if (nextIndex !== null) {
      event.preventDefault()
      optionRefs.current[nextIndex]?.focus()
    }
  }

  const validTarget = assignWholeRole ? selectedRole !== '' : selectedUserId !== ''
  const canSubmit = !busy && !completed && !loading && errorKey === null && validTarget && reason.trim() !== ''

  const submit = async () => {
    if (!canSubmit) return
    const ok = await onReassign({
      ...(assignWholeRole ? { assignmentRole: selectedRole } : { assigneeId: selectedUserId }),
      reason: reason.trim(),
    })
    if (ok) {
      setReason('')
      setSelectedUserId('')
      setAssignWholeRole(false)
    }
  }

  return (
    <Card className="flex flex-1 flex-col gap-0 py-0">
      <CardHeader className="flex flex-row items-center gap-2 border-b border-border px-6 py-4">
        <UserCogIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
        <CardTitle>
          <h3 className="text-sm font-semibold">{t('runtime.reassign')}</h3>
        </CardTitle>
      </CardHeader>
      <CardContent className="flex flex-1 flex-col p-6">
        {completed ? (
          <p className="text-sm text-muted-foreground">{t('runtime.alreadyCompleted')}</p>
        ) : errorKey ? (
          <Alert variant={errorKey === 'runtime.reassignForbidden' ? 'warning' : 'destructive'}>
            <AlertDescription>{t(errorKey)}</AlertDescription>
          </Alert>
        ) : (
          <fieldset className="flex flex-1 flex-col gap-4" disabled={busy}>
            <legend className="sr-only">{t('runtime.reassign')}</legend>

            <div className="space-y-1.5">
              <label htmlFor="reassign-role-select" className="block text-sm font-medium text-foreground">
                {t('runtime.reassignRoleStep')}
              </label>
              {loading && roles.length === 0 ? (
                <Skeleton className="h-10 w-full" />
              ) : (
                <ChoiceSelect
                  id="reassign-role-select"
                  label={t('runtime.reassignRoleStep')}
                  value={selectedRole}
                  options={roles.map((role) => ({ value: role, label: role }))}
                  placeholder={t('runtime.reassignRolePlaceholder')}
                  disabled={loading || roles.length === 0}
                  onChange={handleRoleChange}
                  className="w-full"
                />
              )}
            </div>

            <div className="space-y-2">
              <div className="flex items-center justify-between gap-2">
                <label htmlFor="reassign-user-search" className="text-sm font-medium text-foreground">
                  {t('runtime.reassignUsersLabel')}
                </label>
                {selectedUser && !assignWholeRole && (
                  <Badge variant="gold" className="max-w-44 truncate text-[0.6875rem]">
                    {t('runtime.reassignSelectedUser').replace('{name}', selectedUser.displayName)}
                  </Badge>
                )}
              </div>

              {loading ? (
                <div role="status" aria-label={t('common.loading')} className="space-y-2">
                  <Skeleton className="h-9 w-full" />
                  <Skeleton className="h-12 w-full" />
                  <Skeleton className="h-12 w-full" />
                </div>
              ) : users.length === 0 ? (
                <div className="flex items-center gap-2 rounded-[var(--radius)] border border-dashed border-border bg-muted/30 px-3 py-4 text-xs text-muted-foreground">
                  <UsersIcon className="size-4 shrink-0" aria-hidden="true" />
                  <span>{t('runtime.noUsersInRole')}</span>
                </div>
              ) : (
                <>
                  <div className="relative">
                    <SearchIcon
                      aria-hidden="true"
                      className="pointer-events-none absolute start-3 top-1/2 size-4 -translate-y-1/2 text-muted-foreground"
                    />
                    <Input
                      id="reassign-user-search"
                      type="search"
                      value={searchQuery}
                      onChange={(event) => setSearchQuery(event.target.value)}
                      placeholder={t('runtime.reassignUserSearch')}
                      aria-label={t('runtime.reassignUserSearch')}
                      className="ps-9"
                    />
                  </div>

                  {filteredUsers.length === 0 ? (
                    <p className="rounded-[var(--radius)] border border-dashed border-border px-3 py-3 text-center text-xs text-muted-foreground">
                      {t('runtime.noMatchingUsers')}
                    </p>
                  ) : (
                    <div
                      role="listbox"
                      aria-label={t('runtime.reassignUsersLabel')}
                      className="max-h-52 space-y-1 overflow-y-auto overscroll-contain rounded-[var(--radius)] border border-border bg-muted/20 p-1.5"
                    >
                      {filteredUsers.map((user, index) => {
                        const selected = !assignWholeRole && selectedUserId === user.id
                        return (
                          <button
                            key={user.id}
                            ref={(el) => { optionRefs.current[index] = el }}
                            type="button"
                            role="option"
                            aria-selected={selected}
                            onKeyDown={(event) => handleOptionKeyDown(index, event)}
                            onClick={() => {
                              setAssignWholeRole(false)
                              setSelectedUserId(user.id)
                            }}
                            className={cn(
                              'flex min-h-11 w-full cursor-pointer items-center gap-2.5 rounded-[calc(var(--radius)-2px)] px-2.5 py-2 text-start transition-[background-color,border-color,box-shadow] duration-150',
                              'outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
                              selected
                                ? 'bg-[var(--primary-soft)] text-foreground ring-1 ring-[var(--primary-border)]'
                                : 'hover:bg-card hover:shadow-[var(--shadow-xs)]',
                            )}
                          >
                            <span
                              aria-hidden="true"
                              className={cn(
                                'flex size-8 shrink-0 items-center justify-center rounded-full text-xs font-bold ring-1',
                                selected
                                  ? 'bg-primary text-primary-foreground ring-primary/30'
                                  : 'bg-[var(--primary-soft)] text-primary ring-[var(--primary-border)]',
                              )}
                            >
                              {userInitials(user.displayName || user.username)}
                            </span>
                            <span className="min-w-0 flex-1">
                              <span className="block truncate text-sm font-medium text-foreground">
                                {user.displayName}
                              </span>
                              <span className="block truncate text-xs text-muted-foreground">
                                <span className="egx-brand inline-block">@{user.username}</span>
                                {user.department ? ` · ${user.department}` : ''}
                              </span>
                            </span>
                            {selected && (
                              <CheckIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
                            )}
                          </button>
                        )
                      })}
                    </div>
                  )}
                </>
              )}
            </div>

            <label
              htmlFor="reassign-whole-role"
              className={cn(
                'flex min-h-11 cursor-pointer items-start gap-2.5 rounded-[var(--radius)] border px-3 py-2.5 text-xs transition-colors',
                assignWholeRole
                  ? 'border-[var(--primary-border)] bg-[var(--primary-soft)]'
                  : 'border-border bg-muted/25 hover:border-border/80',
                !selectedRole && 'cursor-not-allowed opacity-50',
              )}
            >
              <Checkbox
                id="reassign-whole-role"
                checked={assignWholeRole}
                disabled={!selectedRole || loading}
                onCheckedChange={(checked) => {
                  const next = checked === true
                  setAssignWholeRole(next)
                  if (next) setSelectedUserId('')
                }}
                className="mt-0.5"
              />
              <span className="space-y-0.5">
                <span className="block font-medium text-foreground">{t('runtime.reassignWholeRole')}</span>
                <span className="block text-[0.6875rem] text-muted-foreground">{t('runtime.reassignWholeRoleHint')}</span>
              </span>
            </label>

            <div className="space-y-1.5">
              <label htmlFor="reassign-reason" className="block text-sm font-medium text-foreground">
                {t('runtime.reason')}
              </label>
              <Input
                id="reassign-reason"
                type="text"
                value={reason}
                placeholder={t('runtime.reasonPlaceholder')}
                onChange={(event) => setReason(event.target.value)}
              />
            </div>

            <Button
              type="button"
              variant="outline"
              className="mt-auto w-full max-md:min-h-11"
              disabled={!canSubmit}
              onClick={() => void submit()}
            >
              {t('runtime.reassign')}
            </Button>
          </fieldset>
        )}
      </CardContent>
    </Card>
  )
}
