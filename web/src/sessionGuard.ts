// Every SPA screen needs a session (the BFF answers 401 without one). A visitor with no session,
// or whose session ended while the tab stayed open, goes to the login screen and comes back here.
const PUBLIC_PATHS = ['/privacy']
const LAST_REDIRECT = 'egx.loginRedirectAt'
// A login that does not create a session must not loop; one redirect per 10 seconds.
const LOOP_WINDOW_MS = 10_000

export function redirectToLogin(): void {
  const last = Number(sessionStorage.getItem(LAST_REDIRECT) ?? 0)
  if (Date.now() - last < LOOP_WINDOW_MS) return
  sessionStorage.setItem(LAST_REDIRECT, String(Date.now()))
  location.replace(`/bff/login?returnUrl=${encodeURIComponent(location.pathname + location.search)}`)
}

function isOwnApi(input: RequestInfo | URL): boolean {
  const url = new URL(typeof input === 'string' || input instanceof URL ? input : input.url, location.href)
  return url.origin === location.origin && (url.pathname.startsWith('/api/') || url.pathname.startsWith('/bff/'))
}

export function guardSession(): void {
  if (PUBLIC_PATHS.includes(location.pathname)) return
  const original = window.fetch.bind(window)
  window.fetch = async (input, init) => {
    const response = await original(input, init)
    if (response.status === 401 && isOwnApi(input)) redirectToLogin()
    return response
  }
  void window.fetch('/bff/user', { credentials: 'same-origin' }).catch(() => undefined)
}
