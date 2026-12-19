import {useWorkspace} from '../../app/workspace'
import {NavButton} from '../../components/NavButton'
import {useStashes} from './stashes'

/**
 * The Workspace section's Changes, Files, Stashes and Shelves tabs. Each tab draws them at the top of its list pane, so
 * they share one row with the Diff and Details tabs over the detail pane. Shelves has no count: they live on the server,
 * and every tab would have to ask it.
 */
export function WorkspaceTabs() {
    const {status} = useWorkspace()
    const {stashes} = useStashes()
    const changes = status?.changes.length ?? 0
    const stashed = stashes?.length ?? 0
    return (
        <nav className="section-tabs" aria-label="Workspace">
            <NavButton to="/workspace/changes">
                Changes
                {changes > 0 && <span className="count">{changes.toLocaleString()}</span>}
            </NavButton>
            <NavButton to="/workspace/files">Files</NavButton>
            <NavButton to="/workspace/stashes">
                Stashes
                {stashed > 0 && <span className="count">{stashed.toLocaleString()}</span>}
            </NavButton>
            <NavButton to="/workspace/shelves">Shelves</NavButton>
        </nav>
    )
}
