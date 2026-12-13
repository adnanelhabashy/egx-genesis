import type { StringKey } from '../i18n/strings'

/** The states a task can be listed in; the API's validated `state` filter values. */
export const TASK_STATES = ['Pending', 'Queued', 'Claimed', 'Escalated'] as const

export function taskStateKey(state: string): StringKey | null {
  return state === 'Completed' || (TASK_STATES as readonly string[]).includes(state)
    ? `runtime.state.${state}` as StringKey
    : null
}
