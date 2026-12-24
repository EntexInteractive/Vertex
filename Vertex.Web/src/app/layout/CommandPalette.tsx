import {useMemo, useState} from 'react'
import {useNavigate} from 'react-router'
import {Icon, type IconName} from '../../components/Icon'
import {Kbd} from '../../components/ui'
import {fileName, folderOf, plural} from '../../lib/format'
import {canManageAccess, canManageUsers, useSession} from '../session'
import {useShell} from '../shell'
import {hasDesktopHost} from '../../host/client'
import {useWorkspace} from '../workspace'
import {useCanCreateBranch} from '../../features/branches/canCreateBranch'

/** `desktop`: needs a local workspace, so the browser leaves it out. `hidden`: not for this user, e.g. Users without admin. */
type Command = {id: string; label: string; hint?: string; icon: IconName; group: string; run: () => void; disabled?: boolean; desktop?: boolean; hidden?: boolean}

const MAX_FILES = 50

/**
 * Ctrl+K: every action in the app, the branches, recent workspaces and the changed files, searchable by name. New
 * features add their commands here first, so the rail stays small.
 */
export function CommandPalette({onClose}: {onClose: () => void}) {
    const navigate = useNavigate()
    const workspace = useWorkspace()
    const {branches, selectBranch, permissions, project} = useSession()
    const canCreateBranch = useCanCreateBranch()
    const {openDialog, focusSubmit} = useShell()
    const [query, setQuery] = useState('')
    const [active, setActive] = useState(0)

    const {current, status, operation, recent} = workspace
    const commands = useMemo<Command[]>(() => {
        const busy = operation !== undefined
        const list: Command[] = [
            {id: 'sync', desktop: true, group: 'Actions', label: 'Sync with server', hint: status?.newRevisions ? `${status.newRevisions} new` : undefined, icon: 'download', run: () => void workspace.sync(), disabled: !current || busy},
            {id: 'sync-clean', desktop: true, group: 'Actions', label: 'Sync and clean workspace…', icon: 'eraser', run: () => openDialog('sync-clean'), disabled: !current || busy},
            {id: 'new-branch', group: 'Actions', label: 'New branch…', icon: 'branch', run: () => openDialog('new-branch'), hidden: !canCreateBranch, disabled: !project},
            {id: 'submit', desktop: true, group: 'Actions', label: 'Submit changes…', hint: status ? plural(status.changes.length, 'change') : undefined, icon: 'upload', run: () => {
                navigate('/workspace/changes')
                setTimeout(focusSubmit, 0)
            }, disabled: !current || busy},
            {id: 'refresh', desktop: true, group: 'Actions', label: 'Rescan the workspace', icon: 'refresh', run: workspace.refresh, disabled: !current},
            {id: 'reveal', desktop: true, group: 'Actions', label: 'Show the workspace in the file manager', icon: 'external', run: () => void workspace.reveal(''), disabled: !current},
            {id: 'terminal', desktop: true, group: 'Actions', label: 'Open a terminal in the workspace', icon: 'terminal', run: () => void workspace.openTerminal(), disabled: !current},
            {id: 'open', desktop: true, group: 'Workspaces', label: 'Open a workspace folder…', icon: 'folder', run: () => void workspace.browse().catch((e: unknown) => workspace.fail(String(e instanceof Error ? e.message : e)))},
            {id: 'clone', desktop: true, group: 'Workspaces', label: 'Clone a project…', icon: 'download', run: () => openDialog('clone')},
            {id: 'new', desktop: true, group: 'Workspaces', label: 'New project from a folder…', icon: 'plus', run: () => openDialog('new')},
            {id: 'go-changes', desktop: true, group: 'Go to', label: 'Workspace: Changes', icon: 'code', run: () => navigate('/workspace/changes')},
            {id: 'go-files', desktop: true, group: 'Go to', label: 'Workspace: Files', icon: 'folder', run: () => navigate('/workspace/files')},
            {id: 'go-out-of-date', desktop: true, group: 'Go to', label: 'Workspace: Files out of date', icon: 'download', run: () => navigate('/workspace/files?filter=OutOfDate')},
            {id: 'go-locks', desktop: true, group: 'Go to', label: 'Workspace: Locked files', icon: 'lock', run: () => navigate('/workspace/files?filter=Locked')},
            {id: 'go-stashes', desktop: true, group: 'Go to', label: 'Workspace: Stashes', icon: 'archive', run: () => navigate('/workspace/stashes')},
            {id: 'go-shelves', desktop: true, group: 'Go to', label: 'Workspace: Shelves', icon: 'cloud', run: () => navigate('/workspace/shelves')},
            {id: 'go-history', group: 'Go to', label: 'History', icon: 'history', run: () => navigate('/history')},
            {id: 'go-branches', group: 'Go to', label: 'Branches', icon: 'branch', run: () => navigate('/branches')},
            {id: 'go-builds', group: 'Go to', label: 'Builds', icon: 'build', run: () => navigate('/builds')},
            {id: 'go-users', group: 'Go to', label: 'Users', icon: 'users', run: () => navigate('/users/accounts'), hidden: !canManageUsers(permissions)},
            {id: 'go-groups', group: 'Go to', label: 'Users: Groups', icon: 'users', run: () => navigate('/users/groups'), hidden: !canManageUsers(permissions) && !canManageAccess(permissions)},
            {id: 'go-services', group: 'Go to', label: 'Users: Services', icon: 'bot', run: () => navigate('/users/services'), hidden: !canManageUsers(permissions)},
            {id: 'go-access', group: 'Go to', label: 'Users: Project access', icon: 'lock', run: () => navigate('/users/access'), hidden: !canManageAccess(permissions)},
            {id: 'go-agents', group: 'Go to', label: 'Agents', icon: 'server', run: () => navigate('/agents'), hidden: !canManageUsers(permissions)},
            {id: 'add-agent', group: 'Actions', label: 'Add a build agent…', icon: 'server', run: () => navigate('/agents?add=1'), hidden: !canManageUsers(permissions)},
            {id: 'go-account', group: 'Go to', label: 'Account', icon: 'user', run: () => navigate('/account')},
            {id: 'go-tasks', group: 'Previews', label: 'Tasks (preview)', icon: 'tasks', run: () => navigate('/tasks')},
            {id: 'go-bugs', group: 'Previews', label: 'Bugs (preview)', icon: 'bug', run: () => navigate('/bugs')},
        ]

        const desktop = hasDesktopHost()
        for (const branch of branches) {
            if (!desktop) {
                list.push({id: `branch-${branch.id}`, group: 'Show branch', label: branch.name, icon: 'branch', run: () => selectBranch(branch.id)})
                continue
            }
            if (branch.id === current?.branchId) continue
            list.push({id: `branch-${branch.id}`, group: 'Switch branch', label: branch.name, icon: 'branch', run: () => void workspace.switchBranch(branch.id), disabled: !current || busy})
        }

        for (const item of recent) {
            if (item.root === current?.root || !item.exists) continue
            list.push({id: `ws-${item.root}`, group: 'Open workspace', label: item.project ?? item.name, hint: item.root, icon: 'folder', run: () => void workspace.open(item.root)})
        }

        return list.filter(c => !c.hidden && (desktop || !c.desktop))
    }, [workspace, status, current, operation, recent, branches, selectBranch, permissions, project, canCreateBranch, navigate, openDialog, focusSubmit])

    const needle = query.trim().toLocaleLowerCase()
    const visible = useMemo(() => {
        const matching = commands.filter(c => !needle || c.label.toLocaleLowerCase().includes(needle) || c.group.toLocaleLowerCase().includes(needle))
        // Changed files only once there's something to search for; there can be thousands.
        if (needle.length >= 2 && status) {
            let added = 0
            for (const change of status.changes) {
                if (!change.path.toLocaleLowerCase().includes(needle)) continue
                matching.push({
                    id: `file-${change.path}`,
                    group: 'Changed files',
                    label: fileName(change.path),
                    hint: folderOf(change.path) || undefined,
                    icon: 'file',
                    run: () => navigate(`/workspace/changes?select=${encodeURIComponent(change.path)}`),
                })
                if (++added >= MAX_FILES) break
            }
        }
        return matching
    }, [commands, needle, status, navigate])

    const run = (command: Command | undefined) => {
        if (!command || command.disabled) return
        onClose()
        command.run()
    }

    let lastGroup = ''
    return (
        <div className="modal-backdrop palette-backdrop" onMouseDown={event => event.target === event.currentTarget && onClose()}>
            <div className="palette" role="dialog" aria-label="Command palette">
                <label className="palette-input">
                    <Icon name="search" size={16}/>
                    <input
                        autoFocus
                        value={query}
                        placeholder="Type a command, branch or file name"
                        onChange={event => {
                            setQuery(event.target.value)
                            setActive(0)
                        }}
                        onKeyDown={event => {
                            if (event.key === 'ArrowDown') {
                                event.preventDefault()
                                setActive(i => Math.min(visible.length - 1, i + 1))
                            } else if (event.key === 'ArrowUp') {
                                event.preventDefault()
                                setActive(i => Math.max(0, i - 1))
                            } else if (event.key === 'Enter') {
                                run(visible[active])
                            } else if (event.key === 'Escape') {
                                onClose()
                            }
                        }}
                    />
                    <Kbd>Esc</Kbd>
                </label>
                <div className="palette-list" role="listbox">
                    {visible.length === 0 && <p className="palette-empty">Nothing matches “{query}”.</p>}
                    {visible.map((command, index) => {
                        const header = command.group !== lastGroup ? command.group : null
                        lastGroup = command.group
                        return (
                            <div key={command.id}>
                                {header && <div className="menu-label">{header}</div>}
                                <button
                                    type="button"
                                    role="option"
                                    aria-selected={index === active}
                                    className={index === active ? 'active' : ''}
                                    disabled={command.disabled}
                                    onMouseEnter={() => setActive(index)}
                                    onClick={() => run(command)}
                                >
                                    <Icon name={command.icon} size={15}/>
                                    <span>{command.label}</span>
                                    {command.hint && <small>{command.hint}</small>}
                                </button>
                            </div>
                        )
                    })}
                </div>
            </div>
        </div>
    )
}
