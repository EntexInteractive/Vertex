import {Navigate, Outlet} from 'react-router'
import {useSession} from '../../app/session'
import {useWorkspace} from '../../app/workspace'
import {hasDesktopHost} from '../../host/client'
import {WelcomePage} from '../welcome/WelcomePage'

/**
 * The Workspace section (desktop only): this computer's copy of the selected project, as the Changes and Files tabs
 * (`WorkspaceTabs`, drawn by each tab over its list so they line up with the detail pane's tabs). Without a workspace of the project it offers to clone one.
 */
export function WorkspaceLayout() {
    const {project} = useSession()
    const {ready, current} = useWorkspace()

    if (!hasDesktopHost()) return <Navigate to="/history" replace/>
    if (!ready) return null
    if (!current || (project && current.projectId !== project.id)) return <WelcomePage/>

    return (
        <div className="workspace-section">
            <div className="section-body">
                <Outlet/>
            </div>
        </div>
    )
}
