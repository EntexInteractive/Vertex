import {Navigate, NavLink, Outlet} from 'react-router'
import {useSession} from '../../app/session'
import {useWorkspace} from '../../app/workspace'
import {hasDesktopHost} from '../../host/client'
import {WelcomePage} from '../welcome/WelcomePage'
import {WorkspaceToolbar} from './WorkspaceToolbar'

/**
 * The Workspace section (desktop only): this computer's copy of the selected project. The toolbar, then the
 * Changes / Files / History tabs. Without a workspace of the project it offers to clone one.
 */
export function WorkspaceLayout() {
    const {project} = useSession()
    const {ready, current, status} = useWorkspace()

    if (!hasDesktopHost()) return <Navigate to="/history" replace/>
    if (!ready) return null
    if (!current || (project && current.projectId !== project.id)) return <WelcomePage/>

    const changes = status?.changes.length ?? 0
    const incoming = status?.newRevisions ?? 0
    return (
        <div className="workspace-section">
            <WorkspaceToolbar/>
            <nav className="section-tabs" aria-label="Workspace">
                <NavLink to="/workspace/changes">
                    Changes
                    {changes > 0 && <span className="count">{changes.toLocaleString()}</span>}
                </NavLink>
                <NavLink to="/workspace/files">Files</NavLink>
                <NavLink to="/workspace/history">
                    History
                    {incoming > 0 && <span className="count new" title="Revisions you haven't got yet">{incoming >= 100 ? '99+' : incoming} new</span>}
                </NavLink>
            </nav>
            <div className="section-body">
                <Outlet/>
            </div>
        </div>
    )
}
