import { createRoot } from 'react-dom/client'
import { LocaleProvider } from '../i18n/LocaleProvider'
import '../rules/pluginFunctions'
import '../ui/globals.css'
import { initTheme } from '../ui/theme'
import StudioShell from './StudioShell'

initTheme()

const initialSlug = new URLSearchParams(location.search).get('application') ?? undefined

createRoot(document.getElementById('root')!).render(
  <LocaleProvider>
    <StudioShell initialSlug={initialSlug} />
  </LocaleProvider>,
)
