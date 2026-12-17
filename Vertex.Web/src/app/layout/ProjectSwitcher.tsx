import {useEffect, useRef, useState} from 'react'
import {useNavigate} from 'react-router'
import {Icon} from '../../components/Icon'
import {hasDesktopHost} from '../../host/client'
import {useSession} from '../session'
import {useShell} from '../shell'
import {useWorkspace, workspacesOf} from '../workspace'

/**
 * The project everything else in the app is about, at the top of the sidebar. Picking one opens your most recent
 * workspace of it, when this computer has one; the Workspace section offers to clone it otherwise.
 */
export function ProjectSwitcher() {
    const {projects, project, selectProject, session} = useSession()
    const {recent, openForProject, browse, fail} = useWorkspace()
    const {openDialog} = useShell()
    const navigate = useNavigate()
    const [open, setOpen] = useState(false)
    const [filter, setFilter] = useState('')
    const root = useRef<HTMLDivElement>(null)

    useEffect(() => {
        if (!open) return
        const close = (event: MouseEvent | KeyboardEvent) => {
            if (event instanceof KeyboardEvent ? event.key === 'Escape' : !root.current?.contains(event.target as Node)) setOpen(false)
        }
        document.addEventListener('mousedown', close)
        document.addEventListener('keydown', close)
        return () => {
            document.removeEventListener('mousedown', close)
            document.removeEventListener('keydown', close)
        }
    }, [open])

    const desktop = hasDesktopHost()
    const needle = filter.trim().toLocaleLowerCase()
    const visible = projects.filter(p => p.name.toLocaleLowerCase().includes(needle))

    const pick = (id: string, name: string) => {
        setOpen(false)
        selectProject(id)
        if (!desktop) return
        openForProject(id, name).then(found => {
            if (found) navigate('/workspace')
        }, (error: unknown) => fail(error instanceof Error ? error.message : String(error)))
    }

    const action = (run: () => void) => {
        setOpen(false)
        run()
    }

    const name = project?.name ?? (session?.loggedIn === false ? 'Not logged in' : 'No project')
    return (
        <div className="project-switcher" ref={root}>
            <button type="button" className="project-button" aria-expanded={open} onClick={() => {
                setFilter('')
                setOpen(o => !o)
            }}>
                <span className="project-mark" aria-hidden="true">{(project?.name ?? 'V').slice(0, 1).toUpperCase()}</span>
                <span className="project-name">
                    <small>Project</small>
                    <b>{name}</b>
                </span>
                <Icon name="chevron" size={14}/>
            </button>
            {open && (
                <div className="selector-menu project-menu">
                    {projects.length > 6 && (
                        <label>
                            <Icon name="search" size={14}/>
                            <input autoFocus value={filter} onChange={e => setFilter(e.target.value)} placeholder="Filter projects" onKeyDown={event => {
                                if (event.key === 'Enter' && visible.length > 0) pick(visible[0].id, visible[0].name)
                            }}/>
                        </label>
                    )}
                    <div className="menu-label">Projects</div>
                    {visible.length === 0 && <p className="menu-empty">{projects.length === 0 ? 'No projects on this server yet.' : 'No matching projects.'}</p>}
                    {visible.map(item => {
                        const local = desktop && workspacesOf(recent, item).some(r => r.exists)
                        return (
                            <button key={item.id} type="button" className={item.id === project?.id ? 'selected' : ''} onClick={() => pick(item.id, item.name)}>
                                <span className="project-mark small" aria-hidden="true">{item.name.slice(0, 1).toUpperCase()}</span>
                                <span className="menu-text">{item.name}</span>
                                {local && <em className="menu-tag" title="You have a workspace of this project on this computer">On this computer</em>}
                                {item.id === project?.id && <Icon name="check" size={14}/>}
                            </button>
                        )
                    })}
                    {desktop && (
                        <>
                            <hr/>
                            <button type="button" onClick={() => action(() => openDialog('clone'))}>
                                <Icon name="download" size={14}/>
                                Clone a project…
                            </button>
                            <button type="button" onClick={() => action(() => openDialog('new'))}>
                                <Icon name="plus" size={14}/>
                                New project from a folder…
                            </button>
                            <button type="button" onClick={() => action(() => {
                                browse().then(() => navigate('/workspace'), (error: unknown) => fail(error instanceof Error ? error.message : String(error)))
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
