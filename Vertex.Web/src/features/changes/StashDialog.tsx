import {useState} from 'react'
import {type Change, useWorkspace} from '../../app/workspace'
import {Icon} from '../../components/Icon'
import {Modal} from '../../components/ui'
import {fileName, plural} from '../../lib/format'

/**
 * Puts changes aside. `stash` keeps them on this computer, like `vx stash`: the files get their last submitted or
 * synced content back and their locks are released, until the stash is restored from the Stashes tab. `shelve`
 * uploads them to the server, like `vx shelve`: the files and their locks stay, and anyone in the project can unshelve
 * them from the Shelves tab. Null paths take every change.
 */
export function StashDialog({paths, changes, mode = 'stash', onClose}: {
    paths: string[] | null
    changes: readonly Change[]
    mode?: 'stash' | 'shelve'
    onClose: () => void
}) {
    const {stash, shelve} = useWorkspace()
    const [message, setMessage] = useState('')
    const affected = paths === null ? changes : changes.filter(c => paths.some(p => c.path === p || c.path.startsWith(`${p}/`) || c.previousPath === p))
    const single = affected.length === 1 ? fileName(affected[0].path) : undefined
    const verb = mode === 'stash' ? 'Stash' : 'Shelve'
    const one = affected.length === 1

    const submit = () => {
        onClose()
        void (mode === 'stash' ? stash : shelve)(paths, message.trim() || null)
    }

    return (
        <Modal title={single ? `${verb} ${single}?` : `${verb} ${plural(affected.length, 'change')}?`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="button" className="button primary solid" disabled={affected.length === 0} onClick={submit}>
                    <Icon name={mode === 'stash' ? 'archive' : 'cloud'} size={14}/>
                    {verb}
                </button>
            </>
        }>
            {mode === 'stash' ? (
                <p>
                    {one ? 'The file goes' : 'The files go'} back to the version from your last submit or sync, and {one ? 'its lock is' : 'their locks are'} released.
                    Your changes are kept on this computer until you restore them from the Stashes tab. New files are stashed too.
                </p>
            ) : (
                <p>
                    A copy of your {one ? 'change' : 'changes'} is uploaded to the server without submitting. {one ? 'The file and its lock stay' : 'The files and their locks stay'} as
                    they are here. Anyone in the project can unshelve it from the Shelves tab, for a review or on another computer.
                </p>
            )}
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
