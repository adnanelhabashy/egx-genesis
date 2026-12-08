// The Runtime's Form screen (ADR-0003, ADR-0025): the active Release's Form, scoped to the
// Application subdomain the Browser is on (ADR-0020). Submissions go through Records with
// the Form binding (AC3, after #63).
import { useEffect, useState } from 'react'
import FormRenderer from '../forms/FormRenderer'
import { isFormSchema, type FormSchema } from '../forms/schema'

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

export default function RuntimeApp() {
  const [form, setForm] = useState<FormSchema | null>(null)
  const [message, setMessage] = useState('Loading…')
  const [signIn, setSignIn] = useState(false)

  useEffect(() => {
    let active = true
    void (async () => {
      const response = await fetch('/api/forms/active', { credentials: 'same-origin' })
      if (!active) return
      if (response.status === 401) {
        setMessage('Sign in to use this Application.')
        setSignIn(true)
        return
      }
      if (response.status === 404) {
        setMessage('No Form has been published for this Application.')
        return
      }
      if (!response.ok) {
        setMessage(`Could not load the Form (${response.status}).`)
        return
      }
      const content = readContent(await response.json())
      const parsed: unknown = content === undefined ? undefined : JSON.parse(content)
      if (!isFormSchema(parsed)) {
        setMessage('The published Form is not a Form.io schema.')
        return
      }
      setMessage('')
      setForm(parsed)
    })().catch((error: unknown) => {
      if (active) setMessage(String(error))
    })
    return () => { active = false }
  }, [])

  return (
    <main className="egx-page">
      <h1>EGX Genesis</h1>
      {message && <p role="status" aria-live="polite">{message}</p>}
      {signIn && <p><a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}>Sign in</a></p>}
      {form && <FormRenderer schema={form} />}
    </main>
  )
}
