import {useState} from 'react'
import {useSession} from '../../app/session'
import {useWorkspace} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, PaneHeader} from '../../components/ui'
import {plural} from '../../lib/format'

/** The project's branches, which one this workspace is on, and where each merges. Switching is one click. */
export function BranchesPage() {
    const {branches, project} = useSession()
    const workspace = useWorkspace()
    const {status, switchBranch, operation} = workspace
    const [selected, setSelected] = useState<string>()
    // The workspace only counts when it's a copy of the project shown.
    const current = workspace.current && (!project || workspace.current.projectId === project.id) ? workspace.current : undefined

    const byId = new Map(branches.map(b => [b.id, b]))
    const branch = branches.find(b => b.id === (selected ?? current?.branchId))
    const changes = status?.changes.length ?? 0
    const isCurrent = branch?.id === current?.branchId

    const list = (
        <div className="branches-pane">
            <PaneHeader title="Branches" count={branches.length}/>
            <div className="branch-list">
                {branches.length === 0 ? (
                    <EmptyState icon="branch" title="No branches">Pick a project to see its branches.</EmptyState>
                ) : branches.map(b => (
                    <button key={b.id} type="button" className={`branch-row ${b.id === branch?.id ? 'active' : ''}`} onClick={() => setSelected(b.id)}>
                        <Icon name="branch" size={14}/>
                        <span>
                            <b>{b.name}</b>
                            <small>{b.mergeTo ? `merges into ${byId.get(b.mergeTo)?.name ?? 'another branch'}` : b.parentId ? `from ${byId.get(b.parentId)?.name ?? 'another branch'}` : 'first branch'}</small>
                        </span>
                        {b.id === current?.branchId && <em>Current</em>}
                    </button>
                ))}
            </div>
        </div>
    )

    const detail = branch ? (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="branch" size={18}/></span>
                <div>
                    <h2>{branch.name}</h2>
                    <p className="path">{isCurrent ? 'Your workspace is on this branch.' : `A branch of ${project?.name ?? 'this project'}.`}</p>
                </div>
            </header>
            <dl className="detail-facts">
                <dt>Created from</dt>
                <dd>{branch.parentId ? byId.get(branch.parentId)?.name ?? '—' : 'The project’s first branch'}</dd>
                <dt>Merges into</dt>
                <dd>{branch.mergeTo ? <>{byId.get(branch.mergeTo)?.name ?? '—'} <span className="muted">after every submit</span></> : 'Nothing automatically'}</dd>
            </dl>
            {!isCurrent && current && (
                <>
                    {changes > 0 && <Banner tone="warning">{plural(changes, 'file')} changed here. Submit or revert them before switching, so nothing is carried between branches.</Banner>}
                    <div className="detail-actions">
                        <button type="button" className="button primary" disabled={changes > 0 || operation !== undefined} onClick={() => void switchBranch(branch.id)}>
                            <Icon name="branch" size={14}/>
                            Switch to {branch.name}
                        </button>
                    </div>
                    <p className="muted">Switching downloads only the files that differ between the branches.</p>
                </>
            )}
            <p className="muted">Create, delete and merge branches with <code>vx branch</code> and <code>vx merge</code> for now.</p>
        </article>
    ) : (
        <EmptyState icon="branch" title="Select a branch"/>
    )

    return (
        <div className="server-section">
            <header className="section-header">
                <h1><Icon name="branch" size={18}/>Branches</h1>
                {project && <span className="muted">{project.name}</span>}
            </header>
            <div className="section-body"><SplitPane id="branches" list={list} detail={detail} initial={320}/></div>
        </div>
    )
}
