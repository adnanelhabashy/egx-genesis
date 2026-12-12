// The Runtime's Form screen (ADR-0003, ADR-0025): the active Release's Form by stable key
// (#211), scoped to the Application subdomain the Browser is on (ADR-0020). Submissions go
// through Records with the Form binding (AC3, after #63).
import { useEffect, useState } from 'react'
import FormRenderer from '../forms/FormRenderer'
import { isFormSchema, type FormSchema } from '../forms/schema'
import { LanguageSwitch } from '../i18n/LanguageSwitch'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'

type Message = { key: StringKey; detail?: string }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

type RuntimeAppProps = { formKey: string }

export default function RuntimeApp({ formKey }: RuntimeAppProps) {
  const { t } = useLocale()
  const notFound = location.pathname !== '/' && location.pathname !== '/runtime.html'
  const [form, setForm] = useState<FormSchema | null>(null)
  const [message, setMessage] = useState<Message | null>({ key: 'common.loading' })
  const [signIn, setSignIn] = useState(false)

  useEffect(() => {
    if (notFound) return
    let active = true
    void (async () => {
      const response = await fetch(`/api/runtime/forms/${encodeURIComponent(formKey)}`, {
        credentials: 'same-origin',
      })
      if (!active) return
      if (response.status === 401) {
        setMessage({ key: 'runtime.signIn' })
        setSignIn(true)
        return
      }
      if (response.status === 403) {
        setMessage({ key: 'runtime.noMembership' })
        return
      }
      if (response.status === 404) {
        setMessage({ key: 'runtime.noForm' })
        return
      }
      if (!response.ok) {
        setMessage({ key: 'runtime.loadFailed', detail: `${response.status}` })
        return
      }
      const content = readContent(await response.json())
      const parsed: unknown = content === undefined ? undefined : JSON.parse(content)
      if (!isFormSchema(parsed)) {
        setMessage({ key: 'runtime.invalidSchema' })
        return
      }
      setMessage(null)
      setForm(parsed)
    })().catch(() => {
      if (active) setMessage({ key: 'runtime.loadFailed' })
    })
    return () => { active = false }
  }, [notFound, formKey])

  return (
    <main className="egx-page">
      <header>
        <h1>EGX Genesis</h1>
        <LanguageSwitch />
      </header>
      {notFound ? (
        <p role="alert">{t('error.notFound')}</p>
      ) : (
        <>
          {message && (
            <p role="status" aria-live="polite">
              {t(message.key)}{message.detail ? ` (${message.detail})` : ''}
            </p>
          )}
          {signIn && (
            <p>
              <a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname)}`}>
                {t('common.signIn')}
              </a>
            </p>
          )}
          {form && <FormRenderer schema={form} />}
        </>
      )}
    </main>
  )
}
