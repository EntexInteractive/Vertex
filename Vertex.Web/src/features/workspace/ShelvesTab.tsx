import {useState} from 'react'
import {useWorkspace} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, Modal, PaneHeader} from '../../components/ui'
import {call, host, HostError} from '../../host/client'
import {fileName, folderOf, formatBytes, formatDateTime, formatRelativeTime, plural} from '../../lib/format'
import {ChangeBadge} from '../changes/FileDetail'
import {type Shelf, useShelf, useShelves} from './shelves'
import {WorkspaceTabs} from './WorkspaceTabs'

/**
 * Changes uploaded to the server with `vx shelve` or the Changes tab's Shelve action, without submitting them. Anyone
 * in the project can unshelve one into their workspace; files that changed since are left out unless you replace
 * them. Shelves stay until their owner (or a project admin) deletes them.
 */
export function ShelvesTab() {
    const [all, setAll] = useState(false)
    const {shelves, error, reload} = useShelves(all)
    const {operation, unshelve} = useWorkspace()
    const [chosen, setChosen] = useState<number>()
    const [remove, setRemove] = useState<Shelf>()
    const [removeError, setRemoveError] = useState<string>()
    const selected = shelves?.find(s => s.number === chosen) ?? shelves?.[0]
    const {details, error: detailsError} = useShelf(selected?.number)
    const busy = operation !== undefined

    const deleteShelf = async (shelf: Shelf) => {
        try {
            await call(host.POST('/api/workspaces/current/shelves/{number}/delete', {params: {path: {number: shelf.number}}}))
            setRemoveError(undefined)
        } catch (e) {
            setRemoveError(e instanceof HostError ? e.message : String(e))
        }
        reload()
    }

    const list = (
        <div className="files-pane">
            <WorkspaceTabs/>
            <PaneHeader title="Shelves" count={shelves?.length}>
                <button type="button" className="icon-button" title="Read the shelves again" aria-label="Refresh shelves" onClick={reload}>
                    <Icon name="refresh" size={15}/>
                </button>
            </PaneHeader>
            <div className="filter-chips" role="tablist" aria-label="Show">
                <button type="button" role="tab" aria-selected={!all} className={!all ? 'active' : ''} onClick={() => setAll(false)}>Mine</button>
                <button type="button" role="tab" aria-selected={all} className={all ? 'active' : ''} onClick={() => setAll(true)}>Everyone's</button>
            </div>
            {error && <Banner tone="error">{error}</Banner>}
            {removeError && <Banner tone="error" onDismiss={() => setRemoveError(undefined)}>{removeError}</Banner>}
            <div className="changes-list stash-list" role="listbox" aria-label="Shelves">
                {shelves === undefined ? (
                    error ? null : <EmptyState icon="clock" title="Reading shelves…"/>
                ) : shelves.length === 0 ? (
                    <EmptyState icon="cloud" title={all ? 'Nobody has shelved anything' : 'No shelves'}>
                        Shelve changes from the Changes tab to upload them without submitting, for a review, a teammate or another computer.
                    </EmptyState>
                ) : shelves.map(shelf => (
                    <div key={shelf.number} className={`change-row stash-row ${selected?.number === shelf.number ? 'active' : ''}`} role="option"
                         aria-selected={selected?.number === shelf.number} onClick={() => setChosen(shelf.number)} title={formatDateTime(shelf.createdAt)}>
                        <span className="stash-id">{shelf.number}</span>
                        <span className="change-name">
                            {shelf.message ?? plural(shelf.files, 'file')}
                            <small>
                                {shelf.message ? `${plural(shelf.files, 'file')} · ` : ''}{formatRelativeTime(shelf.createdAt)} · on {shelf.branch}{shelf.mine ? '' : ` · ${shelf.owner}`}
                            </small>
                        </span>
                    </div>
                ))}
            </div>
        </div>
    )

    const detail = selected ? (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="cloud" size={18}/></span>
                <div>
                    <h2>{selected.message ?? `Shelf ${selected.number}`}</h2>
                    <p className="path">Shelf {selected.number} · {selected.owner} on {selected.branch} · {formatDateTime(selected.createdAt)} · from {selected.host}</p>
                </div>
            </header>
            <div className="detail-actions">
                <button type="button" className="button primary" disabled={busy} onClick={() => void unshelve(selected.number, false)}
                        title="Bring the shelved changes into this workspace. The shelf stays on the server">
                    <Icon name="download" size={14}/>
                    Unshelve
                </button>
                <button type="button" className="button" disabled={busy} onClick={() => void unshelve(selected.number, true)}
                        title="Also bring in files that changed here or on the server since, replacing what's there now">
                    <Icon name="alert" size={14}/>
                    Replace newer files
                </button>
                <button type="button" className="button danger" disabled={busy} onClick={() => setRemove(selected)}
                        title={selected.mine ? 'Delete the shelf from the server' : 'Only its owner or a project admin can delete it'}>
                    <Icon name="close" size={14}/>
                    Delete…
                </button>
            </div>
            {detailsError && <Banner tone="error">{detailsError}</Banner>}
            {details ? (
                <ul className="stash-entries" aria-label="Shelved files">
                    {details.entries.map(entry => (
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
            ) : !detailsError && <p className="muted">Reading the shelf's files…</p>}
        </article>
    ) : (
        <EmptyState icon="cloud" title="Nothing shelved">Shelves are kept on the server, so anyone in the project can unshelve them.</EmptyState>
    )

    return (
        <>
            <SplitPane id="shelves" list={list} detail={detail} initial={420}/>
            {remove && (
                <Modal title={`Delete shelf ${remove.number}?`} onClose={() => setRemove(undefined)} footer={
                    <>
                        <button type="button" className="button" onClick={() => setRemove(undefined)} autoFocus>Cancel</button>
                        <button type="button" className="button danger solid" onClick={() => {
                            const target = remove
                            setRemove(undefined)
                            void deleteShelf(target)
                        }}>Delete shelf</button>
                    </>
                }>
                    <p>
                        {plural(remove.files, 'shelved change')} will be deleted from the server for everyone.
                        Workspaces that already unshelved it keep their files.{remove.mine ? '' : ` It belongs to ${remove.owner}.`}
                    </p>
                </Modal>
            )}
        </>
    )
}
