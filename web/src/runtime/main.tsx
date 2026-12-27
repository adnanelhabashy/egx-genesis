import { createRoot } from 'react-dom/client'
import { LocaleProvider } from '../i18n/LocaleProvider'
import '../rules/pluginFunctions'
import '../ui/globals.css'
import { initTheme } from '../ui/theme'
import { guardSession } from '../sessionGuard'
import RuntimeApp from './RuntimeApp'

initTheme()
guardSession()

createRoot(document.getElementById('root')!).render(
  <LocaleProvider>
    {/* shortcut: the Start section's Entry Point picks the Form key once #178 lands. */}
    <RuntimeApp formKey="main" />
  </LocaleProvider>,
)
