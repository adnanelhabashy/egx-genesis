import { createRoot } from 'react-dom/client'
import { LocaleProvider } from '../i18n/LocaleProvider'
import RuntimeApp from './RuntimeApp'

createRoot(document.getElementById('root')!).render(
  <LocaleProvider>
    <RuntimeApp />
  </LocaleProvider>,
)
