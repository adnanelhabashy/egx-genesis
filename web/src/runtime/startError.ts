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
