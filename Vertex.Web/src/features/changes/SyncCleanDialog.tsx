import {useWorkspace} from '../../app/workspace'
import {ConfirmDialog} from '../../components/ui'
import {plural} from '../../lib/format'

/**
 * Confirms `vx sync --clean`: throw away every local change, then sync, so the workspace matches the branch exactly.
 */
export function SyncCleanDialog({onClose}: {onClose: () => void}) {
    const {status, operation, sync} = useWorkspace()
    const changes = status?.changes.length ?? 0
    return (
        <ConfirmDialog title="Sync and clean workspace" confirm="Sync and clean workspace" danger busy={operation !== undefined} onClose={onClose} onConfirm={() => {
            onClose()
            void sync(true)
        }}>
            {changes > 0
                ? `Discards ${plural(changes, 'local change')}: new files are deleted, and edited, deleted and moved files restored, so the workspace matches the branch exactly. This can't be undone. Like vx sync --clean.`
                : 'Syncs, then restores any file that differs from the branch, so the workspace matches it exactly. Like vx sync --clean.'}
        </ConfirmDialog>
    )
}
