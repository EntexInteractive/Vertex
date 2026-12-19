import {hasLevel, useSession} from '../../app/session'

/** True when the user may create branches in the selected project (manage access, like `vx branch`). */
export function useCanCreateBranch(): boolean {
    const {permissions, permissionsCurrent} = useSession()
    return permissionsCurrent && hasLevel(permissions?.level, 'Manage')
}

/** Why the New branch button is disabled, for its tooltip. */
export const CREATE_BRANCH_DENIED = 'Creating branches needs manage access to the project. Ask someone who manages it.'
