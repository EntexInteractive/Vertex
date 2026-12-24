import {Avatar} from '../../components/Avatar'
import {Icon, type IconName} from '../../components/Icon'
import {NavButton} from '../../components/NavButton'
import {hasDesktopHost} from '../../host/client'
import {canManageAccess, canManageUsers, type Permissions, useSession} from '../session'
import {useShell} from '../shell'
import {useProjectWorkspace, useWorkspace} from '../workspace'

type Section = {
    path: string
    icon: IconName
    label: string
    desktopOnly?: boolean
    /** Shown only to those who may use it. */
    allowed?: (permissions: Permissions | undefined) => boolean
    badge?: (counts: {changes: number}) => number
}

// The sections of Vertex, about the project picked in the top bar. Only areas that work today get an entry: Code
// Review comes next. Users shows only to those who can run 'vx user' (server admins) or change the project's access
// (manage), and Agents (build machines running VertexAgent, 'vx agent') only to server admins, since agents are shared
// by every project. Actions that don't need a page go in the command palette instead.
const sections: ReadonlyArray<Section> = [
    {path: '/workspace', icon: 'folder', label: 'Workspace', desktopOnly: true, badge: c => c.changes},
    {path: '/history', icon: 'history', label: 'History'},
    {path: '/branches', icon: 'branch', label: 'Branches'},
    {path: '/builds', icon: 'build', label: 'Builds'},
    {path: '/users', icon: 'users', label: 'Users', allowed: p => canManageUsers(p) || canManageAccess(p)},
    {path: '/agents', icon: 'server', label: 'Agents', allowed: canManageUsers},
]

/** The slim column on the left: search, the sections as icons (named on hover), and the account at the bottom. */
export function Rail() {
    const {session, permissions} = useSession()
    const {status} = useWorkspace()
    const own = useProjectWorkspace()
    const {openPalette} = useShell()
    const counts = {changes: own ? status?.changes.length ?? 0 : 0}
    const desktop = hasDesktopHost()

    return (
        <nav className="rail" aria-label="Main navigation">
            <button type="button" className="rail-item" onClick={openPalette} aria-label="Search" data-tip="Search  Ctrl K">
                <Icon name="search" size={18}/>
            </button>
            <hr/>
            {sections.filter(s => (desktop || !s.desktopOnly) && (s.allowed?.(permissions) ?? true)).map(item => {
                const badge = item.badge?.(counts) ?? 0
                return (
                    <NavButton key={item.path} to={item.path} className={({isActive}) => `rail-item ${isActive ? 'active' : ''}`} aria-label={item.label}
                             data-tip={badge > 0 ? `${item.label} · ${badge.toLocaleString()} ${badge === 1 ? 'change' : 'changes'}` : item.label}>
                        <Icon name={item.icon} size={18}/>
                        {badge > 0 && <i className="rail-badge">{badge > 99 ? '99+' : badge}</i>}
                    </NavButton>
                )
            })}
            <div className="rail-spacer"/>
            <NavButton to="/account" className={({isActive}) => `rail-item rail-account ${isActive ? 'active' : ''}`} aria-label="Account"
                     data-tip={session?.loggedIn ? `${session.username} on ${session.server.replace(/^https?:\/\//, '')}` : 'Log in'}>
                {session?.username ? <Avatar person={{name: session.username}}/> : <Icon name="user" size={18}/>}
            </NavButton>
        </nav>
    )
}
