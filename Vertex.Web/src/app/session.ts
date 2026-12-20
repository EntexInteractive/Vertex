import {createContext, useContext} from 'react'
import type {HostError, HostSchemas} from '../host/client'

export type Session = HostSchemas['SessionDto']
export type Project = HostSchemas['ProjectDto']
export type Branch = HostSchemas['BranchDto']
export type Permissions = HostSchemas['PermissionsDto']
export type AccessLevel = HostSchemas['AccessLevel']

const LEVELS: readonly AccessLevel[] = ['None', 'Read', 'Write', 'Manage', 'Admin']

/** True when `level` includes `required`: levels are ordered, each one includes everything below it. */
export function hasLevel(level: AccessLevel | undefined, required: AccessLevel): boolean {
    return LEVELS.indexOf(level ?? 'None') >= LEVELS.indexOf(required)
}

/** Server admins manage users (`vx user`). */
export function canManageUsers(permissions: Permissions | undefined): boolean {
    return permissions?.serverAdmin === true
}

/** Manage access in the project (or server admin) changes its grants (`vx access grant`). */
export function canManageAccess(permissions: Permissions | undefined): boolean {
    return hasLevel(permissions?.level, 'Manage')
}

export type SessionState = {
    /** Who is logged in where. Undefined until the first answer. */
    session: Session | undefined
    /** Why the session, projects or branches couldn't be loaded, if they couldn't. */
    error: HostError | undefined
    setSession: (session: Session) => void

    projects: Project[]
    project: Project | undefined
    selectProject: (id: string) => void

    branches: Branch[]
    branch: Branch | undefined
    selectBranch: (id: string) => void
    /** Loads the project's branches again, e.g. after creating one. */
    reloadBranches: () => void

    /** What the logged-in user may manage: server admin, and their level in the selected project. Undefined while loading. */
    permissions: Permissions | undefined
    /** True once `permissions` is for the selected project; until then it may be the previous project's. */
    permissionsCurrent: boolean
    /** Reloads `permissions`, e.g. after changing your own admin flag or grant. */
    reloadPermissions: () => void
}

export const SessionContext = createContext<SessionState | null>(null)

/** The login and the selected project and branch, shared by the toolbar and every page. */
export function useSession(): SessionState {
    const state = useContext(SessionContext)
    if (!state) throw new Error('useSession must be used inside SessionProvider.')
    return state
}
