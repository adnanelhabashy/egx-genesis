// #243: an Admin lists Partners and creates a Partner with its first Partner Administrator.
// The server authorises and audits every call; a 403 hides the form and list.
import { useCallback, useEffect, useState } from 'react'
import { useLocale } from '../../i18n/LocaleProvider'
import type { StringKey } from '../../i18n/strings'
import { adminWrite } from './adminApi'

type Partner = {
  id: string
  name: string
  administratorEmail: string | null
}

export interface PartnersScreenProps {
  canAdminister: boolean
}

const EMAIL_PATTERN = /^[^@\s]+@[^@\s]+\.[^@\s]+$/

export default function PartnersScreen({ canAdminister }: PartnersScreenProps) {
  const { t } = useLocale()
  const [partners, setPartners] = useState<Partner[] | null>(null)
  const [name, setName] = useState('')
  const [email, setEmail] = useState('')
  const [error, setError] = useState<{ key: StringKey; status?: number } | null>(null)
  const [forbidden, setForbidden] = useState(false)

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/admin/partners', { credentials: 'same-origin' })
      if (response.status === 403) { setForbidden(true); return }
      if (!response.ok) {
        setError({ key: 'partners.loadFailed', status: response.status })
        return
      }
      const body = await response.json() as { items: Partner[] }
      setError(null)
      setPartners(body.items)
    } catch {
      setError({ key: 'partners.loadFailed' })
    }
  }, [])

  useEffect(() => { if (canAdminister) void load() }, [canAdminister, load])

  if (!canAdminister || forbidden) {
    return <p role="alert">{t('partners.noPermission')}</p>
  }

  const create = async (event: { preventDefault: () => void }) => {
    event.preventDefault()
    setError(null)
    try {
      const response = await adminWrite('POST', '/api/admin/partners', {
        name: name.trim(),
        administratorEmail: email.trim(),
      })
      if (response.status === 403) { setForbidden(true); return }
      if (response.status === 409) { setError({ key: 'partners.emailTaken' }); return }
      if (response.status === 502) { setError({ key: 'admin.keycloakUnavailable' }); return }
      if (!response.ok) { setError({ key: 'partners.createFailed' }); return }
      setName('')
      setEmail('')
      await load()
    } catch {
      setError({ key: 'partners.createFailed' })
    }
  }

  return (
    <section aria-labelledby="partners-title">
      <h2 id="partners-title">{t('partners.title')}</h2>
      {error && (
        <p role="alert">
          {t(error.key)}{error.status !== undefined ? ` (${error.status}).` : ''}
        </p>
      )}

      <form onSubmit={event => void create(event)}>
        <label>{t('admin.name')}{' '}
          <input value={name} onChange={event => setName(event.target.value)} required />
        </label>{' '}
        <label>{t('partners.administratorEmail')}{' '}
          <input type="email" value={email} onChange={event => setEmail(event.target.value)} required />
        </label>{' '}
        <button type="submit" disabled={!name.trim() || !EMAIL_PATTERN.test(email.trim())}>
          {t('partners.create')}
        </button>
      </form>

      {partners === null && !error && <p role="status">{t('common.loading')}</p>}
      {partners?.length === 0 && <p>{t('partners.empty')}</p>}
      {partners && partners.length > 0 && (
        <table>
          <thead>
            <tr><th>{t('admin.name')}</th><th>{t('partners.administrator')}</th></tr>
          </thead>
          <tbody>
            {partners.map(partner => (
              <tr key={partner.id}>
                <td><a href={`/admin/partners/${encodeURIComponent(partner.id)}`}>{partner.name}</a></td>
                <td>{partner.administratorEmail}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  )
}
