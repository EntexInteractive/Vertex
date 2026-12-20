import {type FormEvent, useEffect, useState} from 'react'
import {useSession} from '../../app/session'
import {useProjectWorkspace, useShownBranch, useWorkspace} from '../../app/workspace'
import {Icon} from '../../components/Icon'
import {Banner, Modal} from '../../components/ui'
import {call, host, hasDesktopHost} from '../../host/client'
import {errorText} from '../users/errorText'
import {useSwitchBranch} from './useSwitchBranch'

/**
 * Creates a branch, like `vx branch <name> --from <parent> [--merge-to <target>]`: a copy of the parent's files (only
 * metadata is copied, so it's instant), or empty. In the desktop app it then switches the workspace to it unless
 * unticked, asking first about local changes like every switch.
 */
export function NewBranchDialog({parentId, onClose}: {parentId?: string; onClose: () => void}) {
    const {project, branches, reloadBranches, selectBranch} = useSession()
    const own = useProjectWorkspace()
    const shown = useShownBranch()
    const {operation} = useWorkspace()
    const {ask, dialog} = useSwitchBranch()
    const [name, setName] = useState('')
    const [parent, setParent] = useState(parentId ?? shown?.id ?? '')
    const [mergeTo, setMergeTo] = useState('')
    const [switchTo, setSwitchTo] = useState(true)
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const [switching, setSwitching] = useState(false)

    // Once the switch is going (or was cancelled in its own dialog), this dialog is done.
    useEffect(() => {
        if (switching && !dialog) onClose()
    }, [switching, dialog, onClose])

    const trimmed = name.trim()
    const taken = branches.some(b => b.name.toLocaleLowerCase() === trimmed.toLocaleLowerCase())
    const ready = project !== undefined && trimmed.length > 0 && !taken && !busy
    const canSwitch = hasDesktopHost() && own !== undefined

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!ready || !project) return
        setBusy(true)
        setError(undefined)
        try {
            const created = await call(host.POST('/api/projects/{projectId}/branches', {
                params: {path: {projectId: project.id}},
                body: {name: trimmed, parentId: parent || null, mergeToId: mergeTo || null},
            }))
            reloadBranches()
            if (canSwitch && switchTo && !operation) {
                setSwitching(true)
                ask(created.id, created.name, () => selectBranch(created.id))
                return
            }
            if (!own) selectBranch(created.id)
            onClose()
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    if (switching) return <>{dialog}</>

    return (
        <Modal title="New branch" onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="new-branch-form" className="button primary" disabled={!ready}>
                    <Icon name="branch" size={14}/>
                    {canSwitch && switchTo ? 'Create and switch' : 'Create branch'}
                </button>
            </>
        }>
            <form id="new-branch-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Name</span>
                    <input value={name} onChange={e => setName(e.target.value)} autoFocus spellCheck={false} autoComplete="off" maxLength={128} placeholder="e.g. feature-lighting"/>
                    {taken && <small className="field-error">{project?.name} already has a branch named {trimmed}.</small>}
                </label>
                <label className="field">
                    <span>Made from</span>
                    <select value={parent} onChange={e => setParent(e.target.value)}>
                        {branches.map(b => <option key={b.id} value={b.id}>{b.name}</option>)}
                        <option value="">Nothing: start empty</option>
                    </select>
                    <small>{parent ? 'Starts with that branch\'s latest files. Nothing is copied, so it\'s instant.' : 'Starts with no files.'}</small>
                </label>
                <label className="field">
                    <span>Merge into automatically <span className="muted">(optional)</span></span>
                    <select value={mergeTo} onChange={e => setMergeTo(e.target.value)}>
                        <option value="">Nothing</option>
                        {branches.map(b => <option key={b.id} value={b.id}>{b.name}</option>)}
                    </select>
                    <small>Every revision submitted to the new branch is merged on into this one, like <code>vx branch --merge-to</code>.</small>
                </label>
                {canSwitch && (
                    <label className="check-field">
                        <input type="checkbox" checked={switchTo} onChange={e => setSwitchTo(e.target.checked)} disabled={operation !== undefined}/>
                        <span>Switch my workspace to it <small className="muted">Downloads only the files that differ. Asks first if you have local changes.</small></span>
                    </label>
                )}
            </form>
        </Modal>
    )
}
