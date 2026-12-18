import {useWorkspace} from '../../app/workspace'
import {NavButton} from '../../components/NavButton'

/**
 * The Workspace section's Changes and Files tabs. Each tab draws them at the top of its list pane, so they share one
 * row with the Diff and Details tabs over the detail pane.
 */
export function WorkspaceTabs() {
    const {status} = useWorkspace()
    const changes = status?.changes.length ?? 0
    return (
        <nav className="section-tabs" aria-label="Workspace">
            <NavButton to="/workspace/changes">
                Changes
                {changes > 0 && <span className="count">{changes.toLocaleString()}</span>}
            </NavButton>
            <NavButton to="/workspace/files">Files</NavButton>
        </nav>
    )
}
