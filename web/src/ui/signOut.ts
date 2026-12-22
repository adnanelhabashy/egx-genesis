import { csrfToken } from '../csrf'
import { redirectToLogin } from '../sessionGuard'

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
    // No token means the session is already gone: that is signed out, so go to the login screen.
    redirectToLogin()
  }
}
