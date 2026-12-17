import {NavLink} from 'react-router'
import {Avatar} from '../../components/Avatar'
import {Icon, type IconName} from '../../components/Icon'
import {Kbd} from '../../components/ui'
import {hasDesktopHost} from '../../host/client'
import {useSession} from '../session'
import {useShell} from '../shell'
import {useWorkspace} from '../workspace'
import {ProjectSwitcher} from './ProjectSwitcher'

type Section = {path: string; icon: IconName; label: string; desktopOnly?: boolean; badge?: (counts: {changes: number; incoming: number}) => number}

// The sections of Vertex, about the project picked above them. Only areas that work today get an entry: Code Review
// comes next, and Agents (managing Vertex.Agent machines) only for people with manage or admin access. Actions that
// don't need a page go in the command palette instead.
const sections: ReadonlyArray<Section> = [
    {path: '/workspace', icon: 'folder', label: 'Workspace', desktopOnly: true, badge: c => c.changes},
    {path: '/history', icon: 'history', label: 'History'},
    {path: '/branches', icon: 'branch', label: 'Branches'},
]

/** The sidebar: the project switcher, search, the sections, and the account at the bottom. */
export function Rail() {
    const {session, project} = useSession()
    const {current, status} = useWorkspace()
    const {openPalette} = useShell()
    const mine = current !== undefined && (!project || current.projectId === project.id)
    const counts = {changes: mine ? status?.changes.length ?? 0 : 0, incoming: mine ? status?.newRevisions ?? 0 : 0}
    const desktop = hasDesktopHost()

    return (
        <nav className="rail" aria-label="Main navigation">
            <ProjectSwitcher/>
            <button type="button" className="rail-search" onClick={openPalette}>
                <Icon name="search" size={14}/>
                <span>Search</span>
                <Kbd>Ctrl K</Kbd>
            </button>
            <div className="rail-sections">
                {sections.filter(s => desktop || !s.desktopOnly).map(item => {
                    const badge = item.badge?.(counts) ?? 0
                    return (
                        <NavLink key={item.path} to={item.path} className={({isActive}) => (isActive ? 'active' : '')}>
                            <Icon name={item.icon} size={16}/>
                            <span>{item.label}</span>
                            {badge > 0 && <i className="rail-badge">{badge > 999 ? '999+' : badge}</i>}
                        </NavLink>
                    )
                })}
            </div>
            <div className="rail-spacer"/>
            <NavLink to="/account" className={({isActive}) => `rail-account ${isActive ? 'active' : ''}`}
                     title={session?.loggedIn ? `${session.username} on ${session.server}` : 'Log in'}>
                {session?.username ? <Avatar person={{name: session.username}}/> : <Icon name="user" size={16}/>}
                <span>
                    <b>{session?.loggedIn ? session.username : 'Log in'}</b>
                    {session?.server && <small>{session.server.replace(/^https?:\/\//, '')}</small>}
                </span>
            </NavLink>
        </nav>
    )
}
