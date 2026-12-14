import { createRoot } from 'react-dom/client'
import { LocaleProvider } from '../i18n/LocaleProvider'
import '../ui/globals.css'
import StudioShell from './StudioShell'

const initialSlug = new URLSearchParams(location.search).get('application') ?? undefined

createRoot(document.getElementById('root')!).render(
  <LocaleProvider>
    <StudioShell initialSlug={initialSlug} />
  </LocaleProvider>,
)
