import {type ReactNode, useEffect, useMemo, useState} from 'react'
import {call, host, HostError, onNotLoggedIn} from '../host/client'
import {type Branch, type Permissions, type Project, type Session, SessionContext, type SessionState} from './session'

const PROJECT_KEY = 'vertex.project'
const BRANCH_KEY = 'vertex.branch'

function remembered(key: string): string | null {
    try {
        return localStorage.getItem(key)
    } catch {
        return null
    }
}

function remember(key: string, value: string) {
    try {
        localStorage.setItem(key, value)
    } catch {
        // Not remembering the selection only costs a click next time.
    }
}

function toHostError(error: unknown): HostError {
    return error instanceof HostError ? error : new HostError(String(error), 0)
}

/**
 * Loads the session, then the projects once logged in, then the selected project's branches. The selection is
 * remembered per machine, and falls back to the first project and the `main` branch. In the browser, a call the server
 * answers with 401 (the login ended) shows the login page.
 */
export function SessionProvider({children}: {children: ReactNode}) {
    const [session, setSession] = useState<Session>()
    const [projects, setProjects] = useState<Project[]>([])
    /** The login and server the project list was loaded for, so permissions wait for it. */
    const [projectsFor, setProjectsFor] = useState<string>()
    const [branches, setBranches] = useState<Branch[]>([])
    const [projectId, setProjectId] = useState(() => remembered(PROJECT_KEY))
    const [branchId, setBranchId] = useState(() => remembered(BRANCH_KEY))
    const [error, setError] = useState<HostError>()
    const [branchesVersion, setBranchesVersion] = useState(0)

    useEffect(() => {
        const controller = new AbortController()
        call(host.GET('/api/session', {signal: controller.signal})).then(setSession, (e: unknown) => {
            if (!controller.signal.aborted) setError(toHostError(e))
        })
        return () => controller.abort()
    }, [])

    useEffect(() => onNotLoggedIn(() => setSession(current => current && current.loggedIn ? {...current, loggedIn: false, username: null} : current)), [])

    const loggedIn = session?.loggedIn === true
    const server = session?.server
    const login = loggedIn ? `${server} ${session?.username}` : undefined
    useEffect(() => {
        if (!loggedIn) return
        const controller = new AbortController()
        call(host.GET('/api/projects', {signal: controller.signal})).then(
            list => {
                setProjects(list)
                setProjectsFor(login)
                setError(undefined)
            },
            (e: unknown) => {
                if (!controller.signal.aborted) setError(toHostError(e))
            },
        )
        return () => controller.abort()
    }, [loggedIn, server, login])

    const project = projects.find(p => p.id === projectId) ?? projects[0]
    useEffect(() => {
        if (!loggedIn || !project) return
        const controller = new AbortController()
        call(host.GET('/api/projects/{projectId}/branches', {params: {path: {projectId: project.id}}, signal: controller.signal})).then(
            setBranches,
            (e: unknown) => {
                if (!controller.signal.aborted) setError(toHostError(e))
            },
        )
        return () => controller.abort()
    }, [loggedIn, project, branchesVersion])

    const branch = branches.find(b => b.id === branchId) ?? branches.find(b => b.name === 'main') ?? branches[0]

    // Decides whether the Users section shows, so it follows the login and the selected project. The previous answer
    // stays until the next arrives, so switching projects doesn't flash the section away and back; an answer for
    // another login never shows.
    const [permissions, setPermissions] = useState<{login: string; projectId: string | undefined; value: Permissions}>()
    const [permissionsVersion, setPermissionsVersion] = useState(0)
    const projectKey = project?.id
    useEffect(() => {
        // Asked before the project list arrives, the answer would be for no project and hide the section.
        if (!login || projectsFor !== login) return
        const controller = new AbortController()
        call(host.GET('/api/permissions', {params: {query: {projectId: projectKey}}, signal: controller.signal})).then(
            value => setPermissions({login, projectId: projectKey, value}),
            // Without an answer the section stays hidden; the other sections show their own errors.
            () => undefined,
        )
        return () => controller.abort()
    }, [login, projectsFor, projectKey, permissionsVersion])

    const state = useMemo<SessionState>(() => ({
        session,
        error,
        setSession: next => {
            setSession(next)
            setError(undefined)
            if (!next.loggedIn) {
                setProjects([])
                setBranches([])
            }
        },
        projects: loggedIn ? projects : [],
        project: loggedIn ? project : undefined,
        selectProject: id => {
            setProjectId(id)
            remember(PROJECT_KEY, id)
            setBranches([])
        },
        branches: loggedIn ? branches : [],
        branch: loggedIn ? branch : undefined,
        selectBranch: id => {
            setBranchId(id)
            remember(BRANCH_KEY, id)
        },
        reloadBranches: () => setBranchesVersion(n => n + 1),
        permissions: permissions && permissions.login === login ? permissions.value : undefined,
        permissionsCurrent: permissions !== undefined && permissions.login === login && permissions.projectId === project?.id,
        reloadPermissions: () => setPermissionsVersion(n => n + 1),
    }), [session, loggedIn, error, projects, project, branches, branch, permissions, login])

    return <SessionContext.Provider value={state}>{children}</SessionContext.Provider>
}
