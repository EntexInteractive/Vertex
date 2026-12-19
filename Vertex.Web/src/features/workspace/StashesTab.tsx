import {useState} from 'react'
import {useWorkspace} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, Modal, PaneHeader} from '../../components/ui'
import {call, host, HostError} from '../../host/client'
import {fileName, folderOf, formatBytes, formatDateTime, formatRelativeTime, plural} from '../../lib/format'
import {ChangeBadge} from '../changes/FileDetail'
import {type Stash, useStashes} from './stashes'
import {WorkspaceTabs} from './WorkspaceTabs'

/**
 * Changes put aside on this computer with `vx stash` or the Changes tab's Stash action. Restoring puts them back
 * (pop deletes the stash, apply keeps it); files that changed since stay in the stash unless you replace them.
 */
export function StashesTab() {
    const {stashes, error} = useStashes()
    const {operation, unstash} = useWorkspace()
    const [chosen, setChosen] = useState<number>()
    const [drop, setDrop] = useState<Stash>()
    const [dropError, setDropError] = useState<string>()
    const selected = stashes?.find(s => s.id === chosen) ?? stashes?.[0]
    const busy = operation !== undefined

    const dropStash = async (stash: Stash) => {
        try {
            await call(host.POST('/api/workspaces/current/stashes/{id}/drop', {params: {path: {id: stash.id}}}))
            setDropError(undefined)
        } catch (e) {
            setDropError(e instanceof HostError ? e.message : String(e))
        }
    }

    const list = (
        <div className="files-pane">
            <WorkspaceTabs/>
            <PaneHeader title="Stashes" count={stashes?.length}/>
            {error && <Banner tone="error">{error}</Banner>}
            {dropError && <Banner tone="error" onDismiss={() => setDropError(undefined)}>{dropError}</Banner>}
            <div className="changes-list stash-list" role="listbox" aria-label="Stashes">
                {stashes === undefined ? (
                    error ? null : <EmptyState icon="clock" title="Reading stashes…"/>
                ) : stashes.length === 0 ? (
                    <EmptyState icon="archive" title="No stashes">
                        Stash changes from the Changes tab to put them aside without submitting or losing them, for example before switching branches.
                    </EmptyState>
                ) : stashes.map(stash => (
                    <div key={stash.id} className={`change-row stash-row ${selected?.id === stash.id ? 'active' : ''}`} role="option" aria-selected={selected?.id === stash.id}
                         onClick={() => setChosen(stash.id)} title={formatDateTime(stash.createdAt)}>
                        <span className="stash-id">{stash.id}</span>
                        <span className="change-name">
                            {stash.message ?? plural(stash.entries.length, 'file')}
                            <small>{stash.message ? `${plural(stash.entries.length, 'file')} · ` : ''}{formatRelativeTime(stash.createdAt)}{stash.otherBranch && stash.branch ? ` · on ${stash.branch}` : ''}</small>
                        </span>
                    </div>
                ))}
            </div>
        </div>
    )

    const detail = selected ? (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="archive" size={18}/></span>
                <div>
                    <h2>{selected.message ?? `Stash ${selected.id}`}</h2>
                    <p className="path">Stash {selected.id} · {formatDateTime(selected.createdAt)}{selected.branch ? ` · from ${selected.branch}` : ''}</p>
                </div>
            </header>
            {selected.otherBranch && (
                <Banner tone="info" icon="branch">Stashed on {selected.branch ?? 'another branch'}. Files that are the same on this branch restore normally; the rest stay in the stash.</Banner>
            )}
            <div className="detail-actions">
                <button type="button" className="button primary" disabled={busy} onClick={() => void unstash(selected.id, false, false)}
                        title="Put the changes back and delete the stash">
                    <Icon name="upload" size={14}/>
                    Restore
                </button>
                <button type="button" className="button" disabled={busy} onClick={() => void unstash(selected.id, true, false)} title="Put the changes back and keep the stash">
                    <Icon name="copy" size={14}/>
                    Restore and keep
                </button>
                <button type="button" className="button" disabled={busy} onClick={() => void unstash(selected.id, false, true)}
                        title="Also put back files that changed here or on the server since, replacing what's there now">
                    <Icon name="alert" size={14}/>
                    Replace newer files
                </button>
                <button type="button" className="button danger" disabled={busy} onClick={() => setDrop(selected)}>
                    <Icon name="close" size={14}/>
                    Drop…
                </button>
            </div>
            <ul className="stash-entries" aria-label="Stashed files">
                {selected.entries.map(entry => (
                    <li key={entry.path} className="change-row" title={entry.previousPath ? `${entry.previousPath} → ${entry.path}` : entry.path}>
                        <ChangeBadge kind={entry.kind}/>
                        <span className="change-name">
                            {fileName(entry.path)}
                            <small>{entry.previousPath ? `from ${entry.previousPath}` : folderOf(entry.path)}</small>
                        </span>
                        {entry.kind !== 'Deleted' && <span className="muted">{formatBytes(entry.size)}</span>}
                    </li>
                ))}
            </ul>
        </article>
    ) : (
        <EmptyState icon="archive" title="Nothing stashed">Stashes are kept on this computer only, in the workspace's .vx folder.</EmptyState>
    )

    return (
        <>
            <SplitPane id="stashes" list={list} detail={detail} initial={420}/>
            {drop && (
                <Modal title={`Drop stash ${drop.id}?`} onClose={() => setDrop(undefined)} footer={
                    <>
                        <button type="button" className="button" onClick={() => setDrop(undefined)} autoFocus>Cancel</button>
                        <button type="button" className="button danger solid" onClick={() => {
                            const target = drop
                            setDrop(undefined)
                            void dropStash(target)
                        }}>Drop stash</button>
                    </>
                }>
                    <p>{plural(drop.entries.length, 'stashed change')} will be deleted. Stashes are only on this computer, so this can't be undone.</p>
                </Modal>
            )}
        </>
    )
}
