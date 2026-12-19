import {useState} from 'react'
import {type Change, useWorkspace} from '../../app/workspace'
import {Icon} from '../../components/Icon'
import {Modal} from '../../components/ui'
import {fileName, plural} from '../../lib/format'

/**
 * Puts changes aside on this computer, like `vx stash`: the files get their last submitted or synced content back
 * and their locks are released, until the stash is restored from the Stashes tab. Null paths stash every change.
 */
export function StashDialog({paths, changes, onClose}: {paths: string[] | null; changes: readonly Change[]; onClose: () => void}) {
    const {stash} = useWorkspace()
    const [message, setMessage] = useState('')
    const affected = paths === null ? changes : changes.filter(c => paths.some(p => c.path === p || c.path.startsWith(`${p}/`) || c.previousPath === p))
    const single = affected.length === 1 ? fileName(affected[0].path) : undefined

    const submit = () => {
        onClose()
        void stash(paths, message.trim() || null)
    }

    return (
        <Modal title={single ? `Stash ${single}?` : `Stash ${plural(affected.length, 'change')}?`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="button" className="button primary solid" disabled={affected.length === 0} onClick={submit}>
                    <Icon name="archive" size={14}/>
                    Stash
                </button>
            </>
        }>
            <p>
                {affected.length === 1 ? 'The file goes' : 'The files go'} back to the version from your last submit or sync, and {affected.length === 1 ? 'its lock is' : 'their locks are'} released.
                Your changes are kept on this computer until you restore them from the Stashes tab. New files are stashed too.
            </p>
            <form className="form" onSubmit={event => {
                event.preventDefault()
                submit()
            }}>
                <label className="field">
                    <span>Message <span className="muted">(optional)</span></span>
                    <input value={message} onChange={event => setMessage(event.target.value)} placeholder="e.g. Lighting test" autoFocus autoComplete="off"/>
                </label>
            </form>
        </Modal>
    )
}
