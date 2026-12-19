import {useState} from 'react'
import {type SwitchCarry} from '../../app/workspace'
import {Icon} from '../../components/Icon'
import {Modal} from '../../components/ui'
import {plural} from '../../lib/format'

type Choice = Exclude<SwitchCarry, 'None'>

const choices: {value: Choice; label: string; detail: string}[] = [
    {value: 'Carry', label: 'Bring them along', detail: 'Stash them, switch, then restore them on the new branch. Files that differ between the branches stay in the stash.'},
    {value: 'Stash', label: 'Stash and switch', detail: 'Keep them on this computer and leave the new branch clean. Restore them from the Stashes tab when you come back.'},
    {value: 'Shelve', label: 'Shelve and switch', detail: 'Upload them to the server and release their locks. Anyone in the project can unshelve them from the Shelves tab.'},
]

/** Asks what to do with the workspace's local changes before switching to another branch. */
export function SwitchDialog({branchName, changes, onClose, onSwitch}: {
    branchName: string
    changes: number
    onClose: () => void
    onSwitch: (carry: Choice, message: string | null) => void
}) {
    const [choice, setChoice] = useState<Choice>('Carry')
    const [message, setMessage] = useState('')
    const submit = () => onSwitch(choice, choice === 'Carry' ? null : message.trim() || null)

    return (
        <Modal title={`Switch to ${branchName}?`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="button" className="button primary solid" onClick={submit}>
                    <Icon name="branch" size={14}/>
                    {choices.find(c => c.value === choice)!.label}
                </button>
            </>
        }>
            <p>{plural(changes, 'file')} changed here. What should happen to {changes === 1 ? 'it' : 'them'}?</p>
            <form className="form" onSubmit={event => {
                event.preventDefault()
                submit()
            }}>
                <div className="switch-choices" role="radiogroup" aria-label="Your changes">
                    {choices.map(c => (
                        <label key={c.value} className={`switch-choice ${choice === c.value ? 'active' : ''}`}>
                            <input type="radio" name="carry" value={c.value} checked={choice === c.value} onChange={() => setChoice(c.value)}/>
                            <span>
                                {c.label}
                                <small>{c.detail}</small>
                            </span>
                        </label>
                    ))}
                </div>
                {choice !== 'Carry' && (
                    <label className="field">
                        <span>Message <span className="muted">(optional)</span></span>
                        <input value={message} onChange={event => setMessage(event.target.value)} placeholder="e.g. Lighting test" autoComplete="off"/>
                    </label>
                )}
            </form>
        </Modal>
    )
}
