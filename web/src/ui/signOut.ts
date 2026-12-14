import { csrfToken } from '../csrf'

export async function signOut(): Promise<void> {
  // A top-level form navigation, not fetch: the browser must follow the BFF's redirect to
  // Keycloak's end-session endpoint in the address bar, which ends the SSO session. A form
  // cannot set X-CSRF-Token, so the same antiforgery token goes in the standard form field.
  try {
    const token = await csrfToken()
    const form = document.createElement('form')
    form.method = 'post'
    form.action = '/bff/logout'
    const field = document.createElement('input')
    field.type = 'hidden'
    field.name = '__RequestVerificationToken'
    field.value = token
    form.appendChild(field)
    document.body.appendChild(form)
    form.submit()
  } catch {
    // The session is already gone or the token read failed: stay put rather than navigating
    // into a silent re-login; the user can retry Sign out.
  }
}
