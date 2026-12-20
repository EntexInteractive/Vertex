import type {ReactNode} from 'react'
import {Navigate, Outlet} from 'react-router'
import {canManageAccess, canManageUsers, useSession} from '../../app/session'
import {NavButton} from '../../components/NavButton'

/**
 * The Users section: a visual `vx user` (the Users tab, server admins only), `vx group` (the Groups tab: server admins
 * change groups, people who manage the project's access see them read-only), `vx service` (the Services tab, server
 * admins only) and `vx access` (the Access tab, for people with manage access to the selected project). Nobody else
 * sees the section; a direct link sends them home.
 */
export function UsersLayout() {
    const {permissions, permissionsCurrent} = useSession()
    // Wait for the answer about this project: the previous project's could send someone home or show a tab they can't use.
    if (!permissions || !permissionsCurrent) return null
    if (!canManageUsers(permissions) && !canManageAccess(permissions)) return <Navigate to="/" replace/>
    return (
        <div className="users-section">
            <Outlet/>
        </div>
    )
}

/** `/users` opens the first tab the user may use. */
export function UsersIndex() {
    const {permissions} = useSession()
    return <Navigate to={canManageUsers(permissions) ? 'accounts' : 'access'} replace/>
}

/** The section's tabs, drawn at the top of each tab's list so they line up with the detail pane's tabs. */
export function UsersTabs() {
    const {permissions, project} = useSession()
    return (
        <nav className="section-tabs" aria-label="Users">
            {canManageUsers(permissions) && <NavButton to="/users/accounts">Users</NavButton>}
            {(canManageUsers(permissions) || canManageAccess(permissions)) && <NavButton to="/users/groups">Groups</NavButton>}
            {canManageUsers(permissions) && <NavButton to="/users/services">Services</NavButton>}
            {canManageAccess(permissions) && project && <NavButton to="/users/access">Access</NavButton>}
        </nav>
    )
}

/** Shows a tab only to the people it's for; anyone else (e.g. after losing admin) goes to the section's first tab. */
export function AdminOnly({children}: {children: ReactNode}) {
    const {permissions} = useSession()
    return canManageUsers(permissions) ? <>{children}</> : <Navigate to="/users" replace/>
}
