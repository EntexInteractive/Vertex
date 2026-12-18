import {useCallback, useEffect, useMemo, useRef, useState} from 'react'
import {Navigate, Outlet} from 'react-router'
import {CloneDialog, NewProjectDialog} from '../features/welcome/WorkspaceDialogs'
import {CommandPalette} from './layout/CommandPalette'
import {Rail} from './layout/Rail'
import {ResultToast} from './layout/ResultToast'
import {StatusBar} from './layout/StatusBar'
import {TopBar} from './layout/TopBar'
import {useSession} from './session'
import {ShellContext, type ShellDialog, type ShellState} from './shell'
import {useWorkspace} from './workspace'

/**
 * The frame around every page except login: the top bar (project, branch, Sync with server, workspace tools), the
 * icon rail (search, sections, account), the section, and the status bar.
 */
export function AppLayout() {
    const {session} = useSession()
    const {ready} = useWorkspace()
    const [palette, setPalette] = useState(false)
    const [dialog, setDialog] = useState<{kind: ShellDialog; projectId?: string} | null>(null)
    const submitFocus = useRef<(() => void) | null>(null)

    useEffect(() => {
        const onKey = (event: KeyboardEvent) => {
            if ((event.ctrlKey || event.metaKey) && (event.key === 'k' || event.key === 'K' || (event.shiftKey && event.key === 'P'))) {
                event.preventDefault()
                setPalette(open => !open)
            }
        }
        document.addEventListener('keydown', onKey)
        return () => document.removeEventListener('keydown', onKey)
    }, [])

    const closePalette = useCallback(() => setPalette(false), [])
    const closeDialog = useCallback(() => setDialog(null), [])
    const shell = useMemo<ShellState>(() => ({
        openPalette: () => setPalette(true),
        openDialog: (kind, projectId) => setDialog({kind, projectId}),
        focusSubmit: () => submitFocus.current?.(),
        registerSubmitFocus: focus => {
            submitFocus.current = focus
        },
    }), [])

    if (session?.loggedIn === false) return <Navigate to="/account" replace/>

    return (
        <ShellContext.Provider value={shell}>
            <div className="desktop-app">
                <TopBar/>
                <Rail/>
                <main className="app-main">{ready ? <Outlet/> : null}</main>
                <StatusBar/>
                <ResultToast/>
                {palette && <CommandPalette onClose={closePalette}/>}
                {dialog?.kind === 'clone' && <CloneDialog onClose={closeDialog} initialProject={dialog.projectId}/>}
                {dialog?.kind === 'new' && <NewProjectDialog onClose={closeDialog}/>}
            </div>
        </ShellContext.Provider>
    )
}
