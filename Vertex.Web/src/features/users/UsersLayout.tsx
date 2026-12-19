import {Navigate, Outlet} from 'react-router'
import {canManageAccess, canManageUsers, useSession} from '../../app/session'
import {NavButton} from '../../components/NavButton'

/**
 * The Users section: a visual `vx user` (the Users tab, server admins only) and `vx access` (the Access tab, for
 * people with manage access to the selected project). Nobody else sees the section; a direct link sends them home.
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
            {canManageAccess(permissions) && project && <NavButton to="/users/access">Access</NavButton>}
        </nav>
    )
}
