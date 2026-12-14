// #215: the Admin screens write through cookie-authenticated JSON calls (ADR-0025).
import { csrfToken } from '../../csrf'

export async function adminWrite(method: 'POST' | 'PUT' | 'PATCH' | 'DELETE', url: string, body?: unknown): Promise<Response> {
  const headers: Record<string, string> = { 'X-CSRF-Token': await csrfToken() }
  if (body !== undefined) headers['Content-Type'] = 'application/json'
  return fetch(url, {
    method,
    credentials: 'same-origin',
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
  })
}
