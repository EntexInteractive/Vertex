import type {ReactNode} from 'react'
import {Modal} from '../../components/ui'

/** Asks before a change that takes something away, such as disabling a user or revoking access. */
export function ConfirmDialog({title, confirm, danger, busy, children, onConfirm, onClose}: {
    title: string
    confirm: string
    danger?: boolean
    busy?: boolean
    children: ReactNode
    onConfirm: () => void
    onClose: () => void
}) {
    return (
        <Modal title={title} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="button" className={`button ${danger ? 'danger solid' : 'primary'}`} disabled={busy} onClick={onConfirm} autoFocus>{confirm}</button>
            </>
        }>
            <p>{children}</p>
        </Modal>
    )
}
