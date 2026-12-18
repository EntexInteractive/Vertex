import {type KeyboardEvent, type MouseEvent, useCallback, useEffect, useMemo, useRef, useState} from 'react'
import {useSearchParams} from 'react-router'
import {useWorkspace} from '../../app/workspace'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, ContextMenu, DetailTabs, DiffPlaceholder, type MenuItem, Modal} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, host, HostError, type HostSchemas} from '../../host/client'
import {folderOf, formatBytes, plural} from '../../lib/format'
import {RevertDialog} from '../changes/RevertDialog'
import {WorkspaceTabs} from './WorkspaceTabs'

type Listing = HostSchemas['FolderListingDto']
type FileEntry = HostSchemas['FileEntryDto']
type FolderEntry = HostSchemas['FolderEntryDto']
type Filter = HostSchemas['FileFilter']

type Row =
    | {type: 'folder'; folder: FolderEntry; depth: number}
    | {type: 'file'; file: FileEntry; depth: number; showFolder: boolean}
    | {type: 'loading'; path: string; depth: number}

type Selection = {type: 'file' | 'folder'; path: string} | undefined
type Menu = {x: number; y: number; items: MenuItem[]}

const ROW_HEIGHT = 30
const FILTERS: ReadonlyArray<{id: Filter; label: string; count: (totals: FolderEntry) => number | undefined}> = [
    {id: 'All', label: 'All files', count: t => t.files},
    {id: 'Edited', label: 'Edited', count: t => t.edited},
    {id: 'OutOfDate', label: 'Out of date', count: t => t.outOfDate},
    {id: 'Locked', label: 'Locked', count: () => undefined},
]

const localLabels: Record<FileEntry['local'], string> = {
    Unchanged: 'Same as the revision you synced',
    Added: 'Added by you',
    Modified: 'Edited by you',
    Deleted: 'Deleted by you',
    Moved: 'Moved by you',
}

const serverLabels: Record<FileEntry['server'], string> = {
    Current: 'Up to date',
    Newer: 'A newer version is on the server',
    Deleted: 'Deleted on the server',
    New: 'New on the server',
}

function errorText(error: unknown): string {
    return error instanceof HostError ? error.message : String(error)
}

async function fetchListing(folder: string, filter: Filter, signal?: AbortSignal): Promise<Listing> {
    return call(host.GET('/api/workspaces/current/files', {params: {query: {folder, filter}}, signal}))
}

/**
 * The whole project, P4V style: every file of the workspace in its folders, with what you changed, what the server
 * has newer and who holds each lock. Folders load as they're expanded, so a project of any size opens at once.
 */
export function FilesTab() {
    const {current, status, sync, reveal, operation} = useWorkspace()
    const [params, setParams] = useSearchParams()
    const filter = (FILTERS.find(f => f.id === params.get('filter'))?.id ?? 'All') as Filter
    const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set())
    const [listings, setListings] = useState<ReadonlyMap<string, Listing>>(() => new Map())
    const [flat, setFlat] = useState<Listing>()
    const [error, setError] = useState<string>()
    const [selection, setSelection] = useState<Selection>()
    const [menu, setMenu] = useState<Menu>()
    const [revert, setRevert] = useState<string[]>()
    const [release, setRelease] = useState<FileEntry>()
    const [message, setMessage] = useState<{tone: 'success' | 'error'; text: string}>()
    const expandedRef = useRef(expanded)
    useEffect(() => {
        expandedRef.current = expanded
    })

    // Reload on every new status: it changes whenever files, locks or the server's revisions change.
    useEffect(() => {
        if (!current) return
        const controller = new AbortController()
        const load = async () => {
            try {
                if (filter !== 'All') {
                    setFlat(await fetchListing('', filter, controller.signal))
                } else {
                    const folders = ['', ...expandedRef.current]
                    const results = await Promise.all(folders.map(folder => fetchListing(folder, 'All', controller.signal).catch((e: unknown) => {
                        // A folder that no longer exists just closes.
                        if (folder && e instanceof HostError && e.status === 404) return undefined
                        throw e
                    })))
                    const next = new Map<string, Listing>()
                    results.forEach((listing, i) => {
                        if (listing) next.set(folders[i], listing)
                    })
                    setListings(next)
                    setExpanded(previous => new Set([...previous].filter(f => next.has(f))))
                }
                setError(undefined)
            } catch (e) {
                if (!controller.signal.aborted) setError(errorText(e))
            }
        }
        void load()
        return () => controller.abort()
    }, [current, status, filter])

    const toggle = useCallback((folder: string) => {
        if (expandedRef.current.has(folder)) {
            setExpanded(previous => {
                const next = new Set(previous)
                next.delete(folder)
                return next
            })
            return
        }
        setExpanded(previous => new Set(previous).add(folder))
        if (!listings.has(folder)) {
            fetchListing(folder, 'All').then(
                listing => setListings(previous => new Map(previous).set(folder, listing)),
                (e: unknown) => setError(errorText(e)),
            )
        }
    }, [listings])

    const rows = useMemo<Row[]>(() => {
        if (filter !== 'All') return (flat?.files ?? []).map(file => ({type: 'file', file, depth: 0, showFolder: true}))
        const out: Row[] = []
        const walk = (folder: string, depth: number) => {
            const listing = listings.get(folder)
            if (!listing) {
                out.push({type: 'loading', path: folder, depth})
                return
            }
            for (const child of listing.folders) {
                out.push({type: 'folder', folder: child, depth})
                if (expanded.has(child.path)) walk(child.path, depth + 1)
            }
            for (const file of listing.files) out.push({type: 'file', file, depth, showFolder: false})
        }
        if (listings.has('')) walk('', 0)
        return out
    }, [filter, flat, listings, expanded])

    const totals = (filter === 'All' ? listings.get('') : flat)?.totals
    const loaded = filter === 'All' ? listings.has('') : flat !== undefined
    const activeIndex = rows.findIndex(row => (row.type === 'file' && selection?.type === 'file' && row.file.path === selection.path) ||
        (row.type === 'folder' && selection?.type === 'folder' && row.folder.path === selection.path))

    const selectRow = (row: Row | undefined) => {
        if (!row || row.type === 'loading') return
        setSelection(row.type === 'file' ? {type: 'file', path: row.file.path} : {type: 'folder', path: row.folder.path})
    }

    const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
        const row = rows[activeIndex]
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault()
            let index = activeIndex
            do index += event.key === 'ArrowDown' ? 1 : -1
            while (index >= 0 && index < rows.length && rows[index].type === 'loading')
            if (index >= 0 && index < rows.length) selectRow(rows[index])
        } else if (row?.type === 'folder' && (event.key === 'Enter' || event.key === 'ArrowRight' || event.key === 'ArrowLeft')) {
            const open = expanded.has(row.folder.path)
            if (event.key === 'Enter' || (event.key === 'ArrowRight') !== open) toggle(row.folder.path)
        }
    }

    const setFilter = (next: Filter) => {
        setSelection(undefined)
        setParams(next === 'All' ? {} : {filter: next}, {replace: true})
    }

    const unlock = async (file: FileEntry) => {
        try {
            const result = await call(host.POST('/api/workspaces/current/unlock', {body: {paths: [file.path]}}))
            setMessage(result.released.length > 0
                ? {tone: 'success', text: `Released the lock on ${file.name}.`}
                : {tone: 'error', text: `Couldn't release ${file.name}: only people with manage access can release other people's locks. Ask ${file.lockedBy?.username} to submit or revert it.`})
        } catch (e) {
            setMessage({tone: 'error', text: errorText(e)})
        }
    }

    const fileActions = (file: FileEntry): MenuItem[] => {
        const onDisk = file.local !== 'Deleted' && file.server !== 'New'
        return [
            ...(file.server !== 'Current' ? [{label: 'Sync with server', icon: 'download' as const, onClick: () => void sync(), disabled: operation !== undefined}] : []),
            {label: 'Show in file manager', icon: 'external', onClick: () => void reveal(onDisk ? file.path : folderOf(file.path))},
            {label: 'Copy path', icon: 'copy', onClick: () => void navigator.clipboard?.writeText(file.path)},
            ...(file.lockedBy ? ['separator' as const, {label: 'Release lock…', icon: 'unlock' as const, danger: true, onClick: () => setRelease(file)}] : []),
            ...(file.local !== 'Unchanged' ? ['separator' as const, {label: 'Revert…', icon: 'undo' as const, danger: true, onClick: () => setRevert([file.path]), disabled: operation !== undefined}] : []),
        ]
    }

    const openMenu = (event: MouseEvent, row: Row) => {
        event.preventDefault()
        selectRow(row)
        if (row.type === 'file') setMenu({x: event.clientX, y: event.clientY, items: fileActions(row.file)})
        if (row.type === 'folder') {
            setMenu({
                x: event.clientX, y: event.clientY, items: [
                    {label: expanded.has(row.folder.path) ? 'Collapse' : 'Expand', icon: 'chevron', onClick: () => toggle(row.folder.path)},
                    {label: 'Show in file manager', icon: 'external', onClick: () => void reveal(row.folder.path)},
                    {label: 'Copy path', icon: 'copy', onClick: () => void navigator.clipboard?.writeText(row.folder.path)},
                    ...(row.folder.edited > 0 ? ['separator' as const, {label: `Revert ${plural(row.folder.edited, 'change')}…`, icon: 'undo' as const, danger: true, onClick: () => setRevert([row.folder.path]), disabled: operation !== undefined}] : []),
                ],
            })
        }
    }

    const selectedFile = selection?.type === 'file' ? rows.find((r): r is Extract<Row, {type: 'file'}> => r.type === 'file' && r.file.path === selection.path)?.file : undefined
    const selectedFolder = selection?.type === 'folder' ? rows.find((r): r is Extract<Row, {type: 'folder'}> => r.type === 'folder' && r.folder.path === selection.path)?.folder : undefined

    const list = (
        <div className="files-pane">
            <WorkspaceTabs/>
            <div className="filter-chips" role="tablist" aria-label="Show">
                {FILTERS.map(item => {
                    const count = item.id === 'Locked' ? (filter === 'Locked' ? flat?.files.length : undefined) : totals ? item.count(totals) : undefined
                    return (
                        <button key={item.id} type="button" role="tab" aria-selected={filter === item.id} className={filter === item.id ? 'active' : ''} onClick={() => setFilter(item.id)}>
                            {item.label}
                            {count !== undefined && count > 0 && <span className="count">{count.toLocaleString()}</span>}
                        </button>
                    )
                })}
            </div>
            {message && <Banner tone={message.tone} onDismiss={() => setMessage(undefined)}>{message.text}</Banner>}
            {error && <Banner tone="error">{error}</Banner>}
            {flat?.truncated && <Banner tone="info">Showing the first {flat.files.length.toLocaleString()} files.</Banner>}
            <div className="changes-list">
                {!loaded ? (
                    error ? null : <EmptyState icon="clock" title="Reading the workspace…"/>
                ) : rows.length === 0 ? (
                    <EmptyState icon={filter === 'Locked' ? 'lock' : filter === 'OutOfDate' ? 'check' : 'folder'} title={emptyTitle(filter)}>{emptyText(filter)}</EmptyState>
                ) : (
                    <VirtualList items={rows} rowHeight={ROW_HEIGHT} label="Files" activeIndex={activeIndex} onKeyDown={onKeyDown} render={row => (
                        <FileRow row={row} active={rows.indexOf(row) === activeIndex} open={row.type === 'folder' && expanded.has(row.folder.path)}
                                 onSelect={() => selectRow(row)} onToggle={() => row.type === 'folder' && toggle(row.folder.path)} onMenu={event => openMenu(event, row)}/>
                    )}/>
                )}
            </div>
        </div>
    )

    const info = selectedFile ? (
        <FileInfo file={selectedFile} actions={fileActions(selectedFile)}/>
    ) : (
        <FolderInfo folder={selectedFolder} totals={totals} onSync={() => void sync()} busy={operation !== undefined}
                    onReveal={() => void reveal(selectedFolder?.path ?? '')}/>
    )
    const detail = (
        <DetailTabs label="File" tabs={[
            {id: 'diff', label: 'Diff', content: <DiffPlaceholder path={selectedFile?.path} detail={selectedFile ? describeShort(selectedFile) : undefined}/>},
            {id: 'details', label: 'Details', content: info},
        ]}/>
    )

    return (
        <>
            <SplitPane id="files" list={list} detail={detail} initial={460}/>
            {menu && <ContextMenu x={menu.x} y={menu.y} items={menu.items} onClose={() => setMenu(undefined)}/>}
            {revert && <RevertDialog paths={revert} changes={status?.changes ?? []} onClose={() => setRevert(undefined)}/>}
            {release && (
                <Modal title={`Release ${release.name}?`} onClose={() => setRelease(undefined)} footer={
                    <>
                        <button type="button" className="button" onClick={() => setRelease(undefined)} autoFocus>Cancel</button>
                        <button type="button" className="button danger solid" onClick={() => {
                            const target = release
                            setRelease(undefined)
                            void unlock(target)
                        }}>Release lock</button>
                    </>
                }>
                    <p>
                        {release.lockedBy?.sameUser ? `You locked this file in another workspace on ${release.lockedBy.host}.` : `${release.lockedBy?.username} locked this file on ${release.lockedBy?.host}.`}{' '}
                        Release it only if that workspace is gone or they agreed: if they still have changes, both of you could edit it at once.
                    </p>
                </Modal>
            )}
        </>
    )
}

function emptyTitle(filter: Filter): string {
    switch (filter) {
        case 'Edited':
            return 'Nothing edited'
        case 'OutOfDate':
            return 'Everything is up to date'
        case 'Locked':
            return 'Nobody holds a lock'
        default:
            return 'No files yet'
    }
}

function emptyText(filter: Filter): string {
    switch (filter) {
        case 'Edited':
            return 'Files you add, edit or delete show up here and on the Changes tab.'
        case 'OutOfDate':
            return 'Your files match the latest revision of the branch.'
        case 'Locked':
            return 'Files are locked while someone changes them, and released when they submit or revert.'
        default:
            return 'Add files to the workspace folder, or sync with the server.'
    }
}

type FileRowProps = {row: Row; active: boolean; open: boolean; onSelect: () => void; onToggle: () => void; onMenu: (event: MouseEvent) => void}

function FileRow({row, active, open, onSelect, onToggle, onMenu}: FileRowProps) {
    const indent = {paddingLeft: 10 + row.depth * 16}
    if (row.type === 'loading') return <div className="change-row file-row loading" style={indent}><span className="twisty-space"/>Loading…</div>

    if (row.type === 'folder') {
        const folder = row.folder
        return (
            <div className={`change-row file-row folder ${active ? 'active' : ''}`} style={indent} onClick={onSelect} onDoubleClick={onToggle} onContextMenu={onMenu} role="option" aria-selected={active}>
                <button type="button" className={`twisty ${open ? '' : 'collapsed'}`} aria-label={open ? 'Collapse' : 'Expand'} onClick={event => {
                    event.stopPropagation()
                    onToggle()
                }}>
                    <Icon name="chevron" size={12}/>
                </button>
                <Icon name="folder" size={14}/>
                <span className="change-name">{folder.name}</span>
                {folder.edited > 0 && <span className="state-chip edited" title={`${plural(folder.edited, 'file')} edited by you`}>{folder.edited.toLocaleString()}</span>}
                {folder.outOfDate > 0 && <span className="state-chip server" title={`${plural(folder.outOfDate, 'file')} newer on the server`}><Icon name="download" size={11}/>{folder.outOfDate.toLocaleString()}</span>}
                {folder.locked > 0 && <span className="state-chip locked" title={`${plural(folder.locked, 'file')} locked by others`}><Icon name="lock" size={11}/>{folder.locked.toLocaleString()}</span>}
                <span className="count">{folder.files.toLocaleString()}</span>
            </div>
        )
    }

    const file = row.file
    const folder = row.showFolder ? folderOf(file.path) : ''
    return (
        <div className={`change-row file-row file ${active ? 'active' : ''} ${file.local === 'Deleted' || file.server === 'New' ? 'absent' : ''}`} style={indent} onClick={onSelect}
             onContextMenu={onMenu} role="option" aria-selected={active} title={describe(file)}>
            {!row.showFolder && <span className="twisty-space"/>}
            <FileStateIcon file={file}/>
            <span className="change-name">
                {file.name}
                {folder && <small>{folder}</small>}
            </span>
            {file.server !== 'Current' && (
                <span className="flag server" title={serverLabels[file.server]}>
                    <Icon name="download" size={13}/>{file.server === 'Newer' ? 'newer' : file.server === 'New' ? 'new' : 'deleted'}
                </span>
            )}
            {file.lockedBy && <span className="flag locked" title={`Locked by ${file.lockedBy.sameUser ? `you on ${file.lockedBy.host}` : `${file.lockedBy.username} on ${file.lockedBy.host}`}`}><Icon name="lock" size={13}/>{file.lockedBy.sameUser ? 'you, elsewhere' : file.lockedBy.username}</span>}
            {file.lockedByMe && <span className="flag mine" title="Locked by you until you submit or revert it"><Icon name="lock" size={13}/></span>}
        </div>
    )
}

/** The square in front of a file: the A / M / D / R of a change, or a plain file. */
function FileStateIcon({file}: {file: FileEntry}) {
    if (file.local === 'Unchanged') {
        return <span className={`file-state ${file.server !== 'Current' ? 'server' : ''}`} title={file.server !== 'Current' ? serverLabels[file.server] : 'Up to date'}>
            <Icon name="file" size={13}/>
        </span>
    }
    const letter = {Added: 'A', Modified: 'M', Deleted: 'D', Moved: 'R'}[file.local]
    return <span className={`change-badge ${file.local.toLowerCase()}`} title={localLabels[file.local]}>{letter}</span>
}

function describeShort(file: FileEntry): string {
    if (file.local !== 'Unchanged') return localLabels[file.local]
    return serverLabels[file.server]
}

function describe(file: FileEntry): string {
    const lines = [file.path]
    if (file.local !== 'Unchanged') lines.push(localLabels[file.local])
    if (file.server !== 'Current') lines.push(serverLabels[file.server])
    if (file.lockedBy) lines.push(`Locked by ${file.lockedBy.sameUser ? `you on ${file.lockedBy.host}` : `${file.lockedBy.username} on ${file.lockedBy.host}`}`)
    if (file.lockedByMe) lines.push('Locked by you')
    return lines.join('\n')
}

function FileInfo({file, actions}: {file: FileEntry; actions: MenuItem[]}) {
    const holder = file.lockedBy
    return (
        <article className="detail">
            <header className="detail-header">
                <FileStateIcon file={file}/>
                <div>
                    <h2>{file.name}</h2>
                    <p className="path">{folderOf(file.path) || 'Workspace root'}</p>
                </div>
            </header>
            {holder && !holder.sameUser && file.local !== 'Unchanged' && (
                <Banner tone="error" icon="lock"><b>{holder.username}</b> on {holder.host} has this file locked, so your change can't be submitted. Wait for them to submit it, or revert yours.</Banner>
            )}
            {holder && !holder.sameUser && file.local === 'Unchanged' && (
                <Banner tone="warning" icon="lock"><b>{holder.username}</b> is working on this file. It's read-only here until they submit or revert it.</Banner>
            )}
            {file.server !== 'Current' && file.local !== 'Unchanged' && (
                <Banner tone="warning" icon="cloud">Someone changed this file on the server since your last sync. Syncing leaves your version alone; revert it to take theirs.</Banner>
            )}
            <dl className="detail-facts">
                <dt>Your copy</dt>
                <dd>{file.server === 'New' && file.local === 'Unchanged' ? 'Not on this computer yet' : localLabels[file.local]}</dd>
                <dt>Server</dt>
                <dd className={file.server !== 'Current' ? 'attention-text' : ''}>{serverLabels[file.server]}</dd>
                <dt>Lock</dt>
                <dd>
                    {holder ? (
                        <span className="holder"><Avatar person={{name: holder.username}}/>{holder.sameUser ? `You, in another workspace on ${holder.host}` : `${holder.username} on ${holder.host}`}</span>
                    ) : file.lockedByMe ? (
                        <span className="holder mine"><Icon name="lock" size={13}/>Locked by you until you submit or revert it</span>
                    ) : (
                        <span className="muted">Not locked. Saving a change locks it for you.</span>
                    )}
                </dd>
                <dt>Size</dt>
                <dd>{file.server === 'New' || file.local === 'Deleted' ? '—' : formatBytes(file.size)}</dd>
                <dt>Path</dt>
                <dd><code>{file.path}</code></dd>
            </dl>
            <div className="detail-actions">
                {actions.filter((a): a is Exclude<MenuItem, 'separator'> => a !== 'separator').map(action => (
                    <button key={action.label} type="button" className={`button ${action.danger ? 'danger' : ''} ${action.label === 'Sync with server' ? 'primary' : ''}`} disabled={action.disabled}
                            onClick={action.onClick}>
                        {action.icon && <Icon name={action.icon} size={14}/>}
                        {action.label}
                    </button>
                ))}
            </div>
        </article>
    )
}

function FolderInfo({folder, totals, onSync, onReveal, busy}: {folder: FolderEntry | undefined; totals: FolderEntry | undefined; onSync: () => void; onReveal: () => void; busy: boolean}) {
    const shown = folder ?? totals
    if (!shown) return <EmptyState icon="folder" title="Select a file"/>
    return (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="folder" size={18}/></span>
                <div>
                    <h2>{folder ? folder.name : 'The whole workspace'}</h2>
                    <p className="path">{folder ? folder.path : 'Select a file to see who has it and whether it\'s current.'}</p>
                </div>
            </header>
            <div className="stat-grid">
                <div><b>{shown.files.toLocaleString()}</b><small>Files</small></div>
                <div className={shown.edited > 0 ? 'edited' : ''}><b>{shown.edited.toLocaleString()}</b><small>Edited by you</small></div>
                <div className={shown.outOfDate > 0 ? 'server' : ''}><b>{shown.outOfDate.toLocaleString()}</b><small>Newer on the server</small></div>
                <div className={shown.locked > 0 ? 'locked' : ''}><b>{shown.locked.toLocaleString()}</b><small>Locked by others</small></div>
            </div>
            <div className="detail-actions">
                {shown.outOfDate > 0 && (
                    <button type="button" className="button primary" onClick={onSync} disabled={busy}>
                        <Icon name="download" size={14}/>
                        Sync with server
                    </button>
                )}
                <button type="button" className="button" onClick={onReveal}>
                    <Icon name="external" size={14}/>
                    Show in file manager
                </button>
            </div>
            {!folder && <p className="muted">Right-click any file or folder for more.</p>}
        </article>
    )
}
