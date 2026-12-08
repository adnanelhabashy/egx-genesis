/** The antiforgery request token for cookie-authenticated writes (ADR-0025): the SPA reads it
 * from JSON after login and echoes it in `X-CSRF-Token`. */
export async function csrfToken(): Promise<string> {
  const response = await fetch('/bff/csrf', { credentials: 'same-origin' })
  const body: unknown = await response.json()
  if (typeof body === 'object' && body !== null && 'token' in body && typeof body.token === 'string')
    return body.token
  throw new Error('No CSRF token in the response.')
}
