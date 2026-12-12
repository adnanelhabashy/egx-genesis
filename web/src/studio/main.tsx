import { createRoot } from 'react-dom/client'
import { LocaleProvider } from '../i18n/LocaleProvider'
import StudioApp from './StudioApp'

createRoot(document.getElementById('root')!).render(
  <LocaleProvider>
    <StudioApp />
  </LocaleProvider>,
)
