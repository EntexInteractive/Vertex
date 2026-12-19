import {createContext, useContext} from 'react'

/** `new-branch` creates a branch (`vx branch`); `sync-clean` confirms `vx sync --clean`. */
export type ShellDialog = 'clone' | 'new' | 'new-branch' | 'sync-clean'

export type ShellState = {
    openPalette: () => void
    /** Opens a shell dialog; `id` preselects the project to clone or the branch to make a new one from. */
    openDialog: (dialog: ShellDialog, id?: string) => void
    /** Moves focus to the submit message box on the Changes tab. */
    focusSubmit: () => void
    registerSubmitFocus: (focus: (() => void) | null) => void
}

export const ShellContext = createContext<ShellState | null>(null)

/** Shell-wide actions: the command palette and the workspace dialogs. */
export function useShell(): ShellState {
    const state = useContext(ShellContext)
    if (!state) throw new Error('useShell must be used inside AppLayout.')
    return state
}
