import {createContext, useContext} from 'react'
import {useSession} from './session'
import type {HostError, HostSchemas} from '../host/client'

export type Workspace = HostSchemas['WorkspaceDto']
export type RecentWorkspace = HostSchemas['RecentWorkspaceDto']
export type WorkspaceStatus = HostSchemas['StatusDto']
export type Change = HostSchemas['ChangeDto']
export type Operation = HostSchemas['OperationDto']
export type OperationPhase = HostSchemas['PhaseDto']
export type SwitchCarry = HostSchemas['SwitchCarryMode']

/** How an operation ended (`OperationResultDto` in C#). */
export type OperationResult = {
    ok: boolean
    summary: string
    warnings: string[]
    conflicts: string[]
    revision: number | null
}

/** `operation.done`. */
export type OperationDone = {id: string; kind: string; result: OperationResult}

/** Something that happened in the project, from the workspace monitor (`workspace.activity`). */
export type Activity = {
    id: number
    kind: 'Locked' | 'Unlocked' | 'Submitted' | 'Conflict'
    username: string
    host: string
    sameUser: boolean
    paths: string[]
    pathCount: number
    revision: number
    message: string | null
    files: number
    at: number
}

export type WorkspaceState = {
    /** False until the first answer from the host. */
    ready: boolean
    current: Workspace | undefined
    recent: RecentWorkspace[]

    /** The last scan of the open workspace. Kept while a new one runs. */
    status: WorkspaceStatus | undefined
    statusError: HostError | undefined
    scanning: boolean

    /** The running submit, sync, revert, stash, unstash, shelve, unshelve, switch or clone. */
    operation: Operation | undefined
    /** The last operation's result until it's dismissed. */
    result: OperationDone | undefined
    dismissResult: () => void

    /** What others did, newest first. */
    activity: Activity[]
    unreadActivity: number
    markActivityRead: () => void
    /** Why the monitor can't reach the server, or undefined. */
    monitorProblem: string | undefined

    refresh: () => void
    open: (path: string) => Promise<void>
    browse: () => Promise<void>
    forget: (root: string) => Promise<void>
    /** Opens the most recently used workspace of a project that's still on disk. False when there is none. */
    openForProject: (projectId: string, projectName: string) => Promise<boolean>
    clone: (projectId: string, folder: string, branch: string | null) => Promise<void>
    init: (folder: string, name: string | null, template: string | null) => Promise<void>
    submit: (message: string, paths: string[]) => Promise<boolean>
    /** Syncs to the latest revision; with `clean`, discards local changes first (like `vx sync -c`). */
    sync: (clean?: boolean) => Promise<void>
    revert: (paths: string[]) => Promise<void>
    /** Puts changes aside in the workspace's local stashes (`vx stash`); null paths stash every change. */
    stash: (paths: string[] | null, message: string | null) => Promise<void>
    /** Puts a stash back: `keep` applies it instead of popping, `force` also replaces files changed since. */
    unstash: (id: number, keep: boolean, force: boolean) => Promise<void>
    /** Uploads changes to the server as a shelf (`vx shelve`); the files and locks stay. Null paths shelve every change. */
    shelve: (paths: string[] | null, message: string | null) => Promise<void>
    /** Brings a shelf's changes in (`vx unshelve`); `force` also replaces files changed since. */
    unshelve: (number: number, force: boolean) => Promise<void>
    /** Switches branch (`vx switch`); `carry` says what to do with local changes, which are refused by default. */
    switchBranch: (branchId: string, carry?: SwitchCarry, message?: string | null) => Promise<void>
    cancel: () => Promise<void>
    reveal: (path: string) => Promise<void>
    /** Opens a terminal in the workspace's root folder. */
    openTerminal: () => Promise<void>
    /** Shows a failure from an action as a result banner. */
    fail: (message: string) => void
}

export const WorkspaceContext = createContext<WorkspaceState | null>(null)

/** The open workspace, its changes and the running operation. */
export function useWorkspace(): WorkspaceState {
    const state = useContext(WorkspaceContext)
    if (!state) throw new Error('useWorkspace must be used inside WorkspaceProvider.')
    return state
}

/**
 * The recent workspaces of one project, newest first. Entries saved before the app recorded project ids are matched
 * by name.
 */
export function workspacesOf(recent: readonly RecentWorkspace[], project: {id: string; name: string} | undefined): RecentWorkspace[] {
    if (!project) return []
    return recent.filter(r => r.projectId ? r.projectId === project.id : r.project === project.name)
}

/** The open workspace when it's a copy of the selected project (the desktop app only), else undefined. */
export function useProjectWorkspace(): Workspace | undefined {
    const {current} = useWorkspace()
    const {project} = useSession()
    return current && (!project || current.projectId === project.id) ? current : undefined
}

/**
 * The branch the app is about, as the top bar shows it: the workspace's branch when a workspace of the project is
 * open, else the branch picked in the top bar.
 */
export function useShownBranch(): {id: string; name: string} | undefined {
    const own = useProjectWorkspace()
    const {branch} = useSession()
    if (own) return {id: own.branchId, name: own.branch}
    return branch ? {id: branch.id, name: branch.name} : undefined
}
