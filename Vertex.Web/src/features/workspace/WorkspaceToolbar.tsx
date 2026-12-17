import {useEffect, useRef, useState} from 'react'
import {useNavigate} from 'react-router'
import {Selector} from '../../app/layout/Selector'
import {useSession} from '../../app/session'
import {useShell} from '../../app/shell'
import {useWorkspace, workspacesOf} from '../../app/workspace'
import {Icon} from '../../components/Icon'
import {formatRelativeTime, formatRevision, plural} from '../../lib/format'
import {RevertDialog} from '../changes/RevertDialog'

/**
 * The Workspace section's toolbar, GitHub Desktop's top bar with P4V's two buttons: which workspace and branch,
 * then Get latest and Submit side by side, always visible, each with its count.
 */
export function WorkspaceToolbar() {
    const {current, status, operation, refresh, reveal, scanning} = useWorkspace()
    const [revert, setRevert] = useState(false)
    const changes = status?.changes ?? []

    return (
        <header className="workspace-toolbar">
            <WorkspacePicker/>
            <BranchPicker/>
            <GetLatestButton/>
            <SubmitButton/>
            <div className="toolbar-spacer"/>
            <button type="button" className="toolbar-icon" title="Rescan the workspace for changes" aria-label="Rescan" onClick={refresh} disabled={scanning || operation !== undefined}>
                <Icon name="refresh" size={16}/>
            </button>
            <button type="button" className="toolbar-icon" title={current ? `Show ${current.root} in the file manager` : undefined} aria-label="Show in file manager"
                    onClick={() => void reveal('')}>
                <Icon name="external" size={16}/>
            </button>
            <button type="button" className="toolbar-icon danger" title="Revert all your changes…" aria-label="Revert all changes" disabled={changes.length === 0 || operation !== undefined}
                    onClick={() => setRevert(true)}>
                <Icon name="undo" size={16}/>
            </button>
            {revert && <RevertDialog paths={changes.map(c => c.path)} changes={changes} onClose={() => setRevert(false)}/>}
        </header>
    )
}

function GetLatestButton() {
    const {status, operation, sync} = useWorkspace()
    const incoming = status?.newRevisions ?? 0
    const busy = operation?.kind === 'sync' || operation?.kind === 'switch'

    const detail = busy
        ? `${operation?.title ?? 'Syncing'}…`
        : !status
            ? 'Checking…'
            : incoming > 0
                ? `${incoming >= 100 ? '99+' : incoming} new ${incoming === 1 ? 'revision' : 'revisions'}`
                : status.syncedRevision > 0 ? `Up to date at ${formatRevision(status.syncedRevision)}` : 'Up to date'

    return (
        <button type="button" className={`toolbar-cell action ${incoming > 0 ? 'highlight' : ''} ${busy ? 'busy' : ''}`} disabled={!status || operation !== undefined}
                onClick={() => void sync()} title="Download the latest revision of the branch. Your changes are kept.">
            <Icon name={busy ? 'refresh' : 'download'} size={18}/>
            <span>
                <small>Get latest</small>
                <b>{detail}</b>
            </span>
            {incoming > 0 && !busy && <i className="toolbar-badge">{incoming >= 100 ? '99+' : incoming}</i>}
        </button>
    )
}

function SubmitButton() {
    const {status, operation} = useWorkspace()
    const {focusSubmit} = useShell()
    const navigate = useNavigate()
    const changes = status?.changes.length ?? 0
    const busy = operation?.kind === 'submit'

    // Files changed both here and on the server hold submit and sync back until they're settled: point at them.
    const conflicts = status?.changes.filter(c => c.serverChanged).length ?? 0
    const attention = conflicts > 0 && !busy

    return (
        <button type="button" className={`toolbar-cell action ${attention ? 'attention' : changes > 0 ? 'highlight' : ''} ${busy ? 'busy' : ''}`}
                disabled={!status || (changes === 0 && !busy) || operation !== undefined}
                onClick={() => {
                    navigate('/workspace/changes')
                    setTimeout(focusSubmit, 0)
                }}
                title={attention
                    ? 'These files changed both here and on the server, so they can\'t be submitted or synced as they are. Revert yours to take the server\'s version (copy your file somewhere first if you need it).'
                    : 'Describe your changes and submit them as one revision'}>
            <Icon name={attention ? 'alert' : busy ? 'refresh' : 'upload'} size={18}/>
            <span>
                <small>Submit</small>
                <b>{busy ? 'Submitting…' : attention ? `${plural(conflicts, 'file')} need attention` : changes > 0 ? plural(changes, 'change') : 'No changes'}</b>
            </span>
            {changes > 0 && !busy && !attention && <i className="toolbar-badge">{changes > 999 ? '999+' : changes}</i>}
        </button>
    )
}

function BranchPicker() {
    const {current, status, switchBranch, fail, operation} = useWorkspace()
    const {branches} = useSession()
    const items = branches.map(b => ({id: b.id, label: b.name}))
    const value = current ? {id: current.branchId, label: current.branch} : undefined

    return (
        <div className="toolbar-cell picker">
            <Selector
                type="Branch"
                icon="branch"
                items={operation ? [] : items}
                value={value}
                placeholder={current?.branch ?? 'main'}
                onSelect={id => {
                    if (id === current?.branchId) return
                    const changes = status?.changes.length ?? 0
                    if (changes > 0) {
                        fail(`${plural(changes, 'file')} changed here. Submit or revert them before switching branches.`)
                        return
                    }
                    void switchBranch(id)
                }}
            />
        </div>
    )
}

/** This computer's workspaces of the project: usually one, sometimes one per branch or drive. */
function WorkspacePicker() {
    const {current, recent, open, browse, forget, fail} = useWorkspace()
    const {project} = useSession()
    const {openDialog} = useShell()
    const [menu, setMenu] = useState(false)
    const root = useRef<HTMLDivElement>(null)

    useEffect(() => {
        if (!menu) return
        const close = (event: MouseEvent | KeyboardEvent) => {
            if (event instanceof KeyboardEvent ? event.key === 'Escape' : !root.current?.contains(event.target as Node)) setMenu(false)
        }
        document.addEventListener('mousedown', close)
        document.addEventListener('keydown', close)
        return () => {
            document.removeEventListener('mousedown', close)
            document.removeEventListener('keydown', close)
        }
    }, [menu])

    const run = (action: () => Promise<void>) => {
        setMenu(false)
        action().catch((error: unknown) => fail(error instanceof Error ? error.message : String(error)))
    }

    const list = workspacesOf(recent, project ?? (current ? {id: current.projectId, name: current.project} : undefined))
    return (
        <div className="toolbar-cell picker selector-wrap" ref={root}>
            <button type="button" className="selector" aria-expanded={menu} onClick={() => setMenu(m => !m)} title={current?.root}>
                <span>
                    <small>Workspace</small>
                    <b>
                        <Icon name="folder" size={14}/>
                        {current?.name ?? 'None open'}
                    </b>
                </span>
                <Icon name="chevron" size={14}/>
            </button>
            {menu && (
                <div className="selector-menu workspace-menu">
                    <div className="menu-label">{project ? `${project.name} on this computer` : 'On this computer'}</div>
                    {list.map(item => {
                        const isCurrent = item.root === current?.root
                        return (
                            <div key={item.root} className={`workspace-item ${isCurrent ? 'selected' : ''} ${item.exists ? '' : 'missing'}`}>
                                <button type="button" disabled={!item.exists} onClick={() => run(() => open(item.root))} title={item.root}>
                                    <Icon name="folder" size={14}/>
                                    <span>
                                        <b>{item.name}</b>
                                        <small>{item.exists ? `${item.branch ?? 'main'} · ${item.root}` : `Missing · ${item.root}`}</small>
                                    </span>
                                    {isCurrent ? <Icon name="check" size={14}/> : <em>{formatRelativeTime(item.lastOpened)}</em>}
                                </button>
                                {!isCurrent && (
                                    <button type="button" className="icon-button" aria-label={`Remove ${item.name} from the list`} title="Remove from the list (files stay)"
                                            onClick={() => run(() => forget(item.root))}>
                                        <Icon name="close" size={13}/>
                                    </button>
                                )}
                            </div>
                        )
                    })}
                    <hr/>
                    <button type="button" onClick={() => {
                        setMenu(false)
                        openDialog('clone', project?.id ?? current?.projectId)
                    }}>
                        <Icon name="download" size={14}/>
                        Clone another copy…
                    </button>
                    <button type="button" onClick={() => run(browse)}>
                        <Icon name="folder" size={14}/>
                        Open a workspace folder…
                    </button>
                </div>
            )}
        </div>
    )
}
