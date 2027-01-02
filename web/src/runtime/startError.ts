import { csrfToken } from '../csrf'

/** A start the server refused with RFC 9457-style `errors`, so the Start screen can show
 * them against the Form's own field labels (checkpoint C3: start fails on `invalid_data`). */
export interface StartFieldError { field: string; message: string }

export class StartRefusedError extends Error {
  readonly status: number
  readonly errors: StartFieldError[]

  constructor(status: number, errors: StartFieldError[]) {
    super(`Start refused (${status})`)
    this.name = 'StartRefusedError'
    this.status = status
    this.errors = errors
  }
}

export function startRefused(status: number, body: unknown): StartRefusedError {
  const errors: StartFieldError[] = []
  if (typeof body === 'object' && body !== null && 'errors' in body
    && typeof body.errors === 'object' && body.errors !== null) {
    for (const [field, value] of Object.entries(body.errors)) {
      if (typeof value === 'string') errors.push({ field, message: value })
      else if (Array.isArray(value))
        for (const message of value)
          if (typeof message === 'string') errors.push({ field, message })
    }
  }
  return new StartRefusedError(status, errors)
}

/** Starts an Entry Point from its Form's data (#178); a repeated startId is one start. */
export async function startEntryPoint(key: string, data: Record<string, unknown>, startId: string):
Promise<{ startId: string; recordId: string }> {
  const token = await csrfToken()
  const response = await fetch(`/api/runtime/entry-points/${encodeURIComponent(key)}/start`, {
    method: 'POST',
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
    body: JSON.stringify({ startId, data }),
  })
  const body: unknown = await response.json().catch(() => undefined)
  if (!response.ok) throw startRefused(response.status, body)
  const started = body as { startId: string; recordId: string }
  return { startId: started.startId, recordId: started.recordId }
}
