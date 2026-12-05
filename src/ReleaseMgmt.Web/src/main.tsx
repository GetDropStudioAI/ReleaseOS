import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import '../../../docs/ui/tokens.css'
import './app.css'
import './ui/ui.css'
import { applyTheme, loadTheme } from './theme'
import App from './App'
import { installWorkspaceHeader } from './workspace'
import { StatusPage } from './observability/StatusPage'

applyTheme(loadTheme())
installWorkspaceHeader()   // REOS-106: every /api/ call names the workspace the person chose
// REOS-206: the public status page needs no session, so it is drawn before (and instead of) the signed-in app
const isStatusPage = window.location.pathname.replace(/\/+$/, '') === '/status'
createRoot(document.getElementById('root')!).render(<StrictMode>{isStatusPage ? <StatusPage /> : <App />}</StrictMode>)
