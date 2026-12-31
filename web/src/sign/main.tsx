import { createRoot } from 'react-dom/client'
import '../ui/globals.css'
import { initTheme } from '../ui/theme'
import SignPage from './SignPage'

initTheme()

createRoot(document.getElementById('root')!).render(<SignPage />)
