import {useEffect, useRef, useState} from 'react'
import {useNavigate} from 'react-router'
import {Icon, type IconName} from '../../components/Icon'
import {hasDesktopHost} from '../../host/client'
import {formatRelativeTime, formatRevision, plural} from '../../lib/format'
import {useSession} from '../session'
import {useShell} from '../shell'
import {useProjectWorkspace, useShownBranch, useWorkspace, workspacesOf} from '../workspace'
import {Selector} from './Selector'

/**
 * The bar across the top of the app, like GitHub Desktop's: the project (with its workspaces on this computer), the
 * branch, Sync with server, and on the right Refresh, Terminal and Explorer. The workspace buttons show only while a
 * workspace of the project is open; in the browser it's just the project and branch.
 */
export function TopBar() {
    const own = useProjectWorkspace()
    const {operation, scanning, refresh, reveal, openTerminal} = useWorkspace()

    return (
        <header className="top-bar">
            <ProjectPicker/>
            <BranchPicker/>
            {own && <SyncButton/>}
            <div className="toolbar-spacer"/>
            {own && (
                <>
                    <ToolButton icon="refresh" label="Refresh" detail="Rescan files" title="Look for changed files in the workspace again" disabled={scanning || operation !== undefined}
                                busy={scanning} onClick={refresh}/>
                    <ToolButton icon="terminal" label="Terminal" detail="Open in" title={`Open a terminal in ${own.root}`} onClick={() => void openTerminal()}/>
                    <ToolButton icon="folder" label={fileManagerName()} detail="Open in" title={`Open ${own.root}`} onClick={() => void reveal('')}/>
                </>
            )}
        </header>
    )
}

function fileManagerName(): string {
    const platform = navigator.userAgent
    return /Mac/i.test(platform) ? 'Finder' : /Windows/i.test(platform) ? 'Explorer' : 'Files'
}

function ToolButton({icon, label, detail, title, onClick, disabled, busy}: {
    icon: IconName
    label: string
    detail: string
    title: string
    onClick: () => void
    disabled?: boolean
    busy?: boolean
}) {
    return (
        <button type="button" className={`toolbar-cell action tool ${busy ? 'busy' : ''}`} onClick={onClick} disabled={disabled} title={title}>
            <Icon name={icon} size={17}/>
            <span>
                <small>{detail}</small>
                <b>{label}</b>
            </span>
        </button>
    )
}

function SyncButton() {
    const {status, operation, sync} = useWorkspace()
    const incoming = status?.newRevisions ?? 0
    const busy = operation?.kind === 'sync' || operation?.kind === 'switch'
    const count = incoming >= 100 ? '99+' : String(incoming)

    const detail = busy
        ? `${operation?.title ?? 'Syncing'}…`
        : !status
            ? 'Checking…'
            : incoming > 0
                ? `${count} new ${incoming === 1 ? 'revision' : 'revisions'}`
                : status.syncedRevision > 0 ? `Up to date at ${formatRevision(status.syncedRevision)}` : 'Up to date'

    return (
        <button type="button" className={`toolbar-cell action sync ${incoming > 0 ? 'highlight' : ''} ${busy ? 'busy' : ''}`} disabled={!status || operation !== undefined}
                onClick={() => void sync()} title="Download the latest revision of the branch. Your changes are kept.">
            <Icon name={busy ? 'refresh' : 'download'} size={18}/>
            <span>
                <small>Sync with server</small>
                <b>{detail}</b>
            </span>
            {incoming > 0 && !busy && <i className="toolbar-badge">{count}</i>}
        </button>
    )
}

/**
 * The branch: with a workspace of the project open, the workspace's branch, and picking another switches it (like
 * `vx switch`); otherwise just the branch the other sections show.
 */
function BranchPicker() {
    const {status, switchBranch, fail, operation} = useWorkspace()
    const own = useProjectWorkspace()
    const {branches, selectBranch} = useSession()
    const shown = useShownBranch()
    const items = branches.map(b => ({id: b.id, label: b.name}))

    return (
        <div className="toolbar-cell picker branch">
            <Selector
                type={own ? 'Current branch' : 'Branch'}
                icon="branch"
                items={own && operation ? [] : items}
                value={shown ? {id: shown.id, label: shown.name} : undefined}
                placeholder="No branch"
                onSelect={id => {
                    if (!own) {
                        selectBranch(id)
                        return
                    }
                    if (id === own.branchId) return
                    const changes = status?.changes.length ?? 0
                    if (changes > 0) {
                        fail(`${plural(changes, 'file')} changed here. Submit, stash or revert them before switching branches.`)
                        return
                    }
                    selectBranch(id)
                    void switchBranch(id)
                }}
            />
        </div>
    )
}

/**
 * The project everything is about, and your workspaces of each on this computer, like GitHub Desktop's repository
 * list. Picking a project opens your most recent workspace of it; the Workspace section offers to clone it otherwise.
 */
function ProjectPicker() {
    const {projects, project, selectProject, session} = useSession()
    const {current, recent, open, openForProject, browse, forget, fail} = useWorkspace()
    const {openDialog} = useShell()
    const navigate = useNavigate()
    const [menu, setMenu] = useState(false)
    const [filter, setFilter] = useState('')
    const root = useRef<HTMLDivElement>(null)
    const desktop = hasDesktopHost()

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

    const needle = filter.trim().toLocaleLowerCase()
    const visible = projects.filter(p => p.name.toLocaleLowerCase().includes(needle))
    const report = (error: unknown) => fail(error instanceof Error ? error.message : String(error))

    const pickProject = (id: string, name: string) => {
        setMenu(false)
        selectProject(id)
        if (!desktop) return
        openForProject(id, name).then(found => {
            if (found) navigate('/workspace')
        }, report)
    }

    const pickWorkspace = (projectId: string, path: string) => {
        setMenu(false)
        selectProject(projectId)
        open(path).then(() => navigate('/workspace'), report)
    }

    const action = (run: () => void) => {
        setMenu(false)
        run()
    }

    const name = project?.name ?? (session?.loggedIn === false ? 'Not logged in' : 'No project')
    return (
        <div className="toolbar-cell picker project selector-wrap" ref={root}>
            <button type="button" className="selector" aria-expanded={menu} onClick={() => {
                setFilter('')
                setMenu(m => !m)
            }} title={current && project && current.projectId === project.id ? current.root : undefined}>
                <span>
                    <small>Current project</small>
                    <b>{name}</b>
                </span>
                <Icon name="chevron" size={14}/>
            </button>
            {menu && (
                <div className="selector-menu project-menu">
                    <label>
                        <Icon name="search" size={14}/>
                        <input autoFocus value={filter} onChange={e => setFilter(e.target.value)} placeholder="Filter projects" onKeyDown={event => {
                            if (event.key === 'Enter' && visible.length > 0) pickProject(visible[0].id, visible[0].name)
                        }}/>
                    </label>
                    <div className="menu-label">Projects</div>
                    {visible.length === 0 && <p className="menu-empty">{projects.length === 0 ? 'No projects on this server yet.' : 'No matching projects.'}</p>}
                    {visible.map(item => {
                        const local = desktop ? workspacesOf(recent, item) : []
                        const selected = item.id === project?.id
                        return (
                            <div key={item.id} className="project-group">
                                <button type="button" className={`project-row ${selected ? 'selected' : ''}`} onClick={() => pickProject(item.id, item.name)}>
                                    <span className="menu-text">{item.name}</span>
                                    {selected && <Icon name="check" size={14}/>}
                                </button>
                                {local.map(ws => {
                                    const isCurrent = ws.root === current?.root
                                    return (
                                        <div key={ws.root} className={`workspace-item nested ${isCurrent ? 'selected' : ''} ${ws.exists ? '' : 'missing'}`}>
                                            <button type="button" disabled={!ws.exists} onClick={() => pickWorkspace(item.id, ws.root)} title={ws.root}>
                                                <Icon name="folder" size={13}/>
                                                <span>
                                                    <b>{ws.name}</b>
                                                    <small>{ws.exists ? `${ws.branch ?? 'main'} · ${ws.root}` : `Missing · ${ws.root}`}</small>
                                                </span>
                                                {isCurrent ? <em className="menu-tag">Open</em> : <em>{formatRelativeTime(ws.lastOpened)}</em>}
                                            </button>
                                            {!isCurrent && (
                                                <button type="button" className="icon-button" aria-label={`Remove ${ws.name} from the list`} title="Remove from the list (files stay)"
                                                        onClick={() => {
                                                            setMenu(false)
                                                            forget(ws.root).catch(report)
                                                        }}>
                                                    <Icon name="close" size={13}/>
                                                </button>
                                            )}
                                        </div>
                                    )
                                })}
                            </div>
                        )
                    })}
                    {desktop && (
                        <>
                            <hr/>
                            <button type="button" onClick={() => action(() => openDialog('clone', project?.id))}>
                                <Icon name="download" size={14}/>
                                Clone a project…
                            </button>
                            <button type="button" onClick={() => action(() => openDialog('new'))}>
                                <Icon name="plus" size={14}/>
                                New project from a folder…
                            </button>
                            <button type="button" onClick={() => action(() => {
                                browse().then(() => navigate('/workspace'), report)
                            })}>
                                <Icon name="folder" size={14}/>
                                Open a workspace folder…
                            </button>
                        </>
                    )}
                </div>
            )}
        </div>
    )
}
