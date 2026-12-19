import {type ReactNode, useState} from 'react'
import {useWorkspace} from '../../app/workspace'
import {SwitchDialog} from './SwitchDialog'

/**
 * Switches the workspace to another branch, like `vx switch`. With local changes it first asks what to do with them,
 * like `vx switch --carry`, `--stash` or `--shelve`; without any it switches straight away. `before` runs once the
 * switch is going ahead (the top bar uses it to show the new branch). Render `dialog` somewhere in the caller.
 */
export function useSwitchBranch(): {ask: (branchId: string, branchName: string, before?: () => void) => void; dialog: ReactNode} {
    const {status, switchBranch} = useWorkspace()
    const [pending, setPending] = useState<{branchId: string; branchName: string; before?: () => void}>()
    const changes = status?.changes.length ?? 0

    const ask = (branchId: string, branchName: string, before?: () => void) => {
        if (changes > 0) {
            setPending({branchId, branchName, before})
            return
        }
        before?.()
        void switchBranch(branchId)
    }

    const dialog = pending && (
        <SwitchDialog branchName={pending.branchName} changes={changes} onClose={() => setPending(undefined)} onSwitch={(carry, message) => {
            setPending(undefined)
            pending.before?.()
            void switchBranch(pending.branchId, carry, message)
        }}/>
    )
    return {ask, dialog}
}
