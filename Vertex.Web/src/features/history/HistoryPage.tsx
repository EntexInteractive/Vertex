import {type KeyboardEvent, useCallback, useMemo, useState} from 'react'
import {useSearchParams} from 'react-router'
import {useSession} from '../../app/session'
import {useProjectWorkspace, useShownBranch, useWorkspace} from '../../app/workspace'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, DetailTabs, DiffPlaceholder, PaneHeader} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, hasDesktopHost, host, HostError, type HostSchemas} from '../../host/client'
import {useHostEvents, useHostQuery} from '../../host/useHost'
import {fileName, folderOf, formatDateTime, formatRelativeTime, formatRevision, plural} from '../../lib/format'

type Revision = HostSchemas['RevisionDto']
type RevisionFile = HostSchemas['RevisionFileDto']
type Files = RevisionFile[] | 'loading' | {error: string}

type Row =
    | {type: 'revision'; revision: Revision; open: boolean}
    | {type: 'file'; revision: Revision; file: RevisionFile}
    | {type: 'note'; revision: Revision; text: string}

type Selection = {number: number; path?: string}

const ROW_HEIGHT = 40
// The list starts at half the window beside the rail; the details take the other half.
const RAIL_WIDTH = 52

/**
 * A branch's revisions, newest first, like P4V's history: expand a revision to list its files, and the right side
 * shows the selected revision or file. The branch is the top bar's (the workspace's when one is open), or one picked
 * on the Branches graph with "Show history" (`?branch=`), which doesn't switch anything.
 */
export function HistoryPage() {
    const session = useSession()
    const {status, sync, operation, reveal} = useWorkspace()
    const own = useProjectWorkspace()
    const shown = useShownBranch()
    const [params, setParams] = useSearchParams()
    const viewing = session.branches.find(b => b.id === params.get('branch') && b.id !== shown?.id)
    const branchId = viewing?.id ?? shown?.id
    const branchName = viewing?.name ?? shown?.name
    const branch = useMemo(() => (branchId && branchName ? {id: branchId, name: branchName} : undefined), [branchId, branchName])
    const project = session.project

    const [reload, setReload] = useState(0)
    const [query, setQuery] = useState('')
    const [selection, setSelection] = useState<Selection>()
    const [expanded, setExpanded] = useState<ReadonlySet<number>>(() => new Set())
    const [files, setFiles] = useState<ReadonlyMap<string, Files>>(() => new Map())

    const revisions = useHostQuery(
        signal => project && branch
            ? call(host.GET('/api/projects/{projectId}/branches/{branchId}/revisions', {
                params: {path: {projectId: project.id, branchId: branch.id}, query: {limit: 500}},
                signal,
            }))
            : Promise.resolve([]),
        [project?.id, branch?.id, reload],
    )

    // A new revision on the branch shows up without a refresh.
    useHostEvents(event => {
        if (event.type === 'workspace.activity' && (event.data as {kind?: string}).kind === 'Submitted') setReload(n => n + 1)
        if (event.type === 'operation.done' && (event.data as {kind?: string}).kind === 'submit') setReload(n => n + 1)
    })

    const filesKey = useCallback((number: number) => `${branch?.id}:${number}`, [branch?.id])

    const loadFiles = useCallback((number: number) => {
        if (!project || !branch) return
        const key = filesKey(number)
        if (files.has(key)) return
        setFiles(previous => new Map(previous).set(key, 'loading'))
        call(host.GET('/api/projects/{projectId}/branches/{branchId}/revisions/{number}/files', {params: {path: {projectId: project.id, branchId: branch.id, number}}})).then(
            list => setFiles(previous => new Map(previous).set(key, list)),
            (error: unknown) => setFiles(previous => new Map(previous).set(key, {error: error instanceof HostError ? error.message : String(error)})),
        )
    }, [project, branch, files, filesKey])

    const toggle = (number: number) => {
        setExpanded(previous => {
            const next = new Set(previous)
            if (next.has(number)) next.delete(number)
            else next.add(number)
            return next
        })
        loadFiles(number)
    }

    const needle = query.trim().toLocaleLowerCase()
    const visible = useMemo(() => (revisions.data ?? []).filter(r =>
        needle.length === 0 ||
        r.message.toLocaleLowerCase().includes(needle) ||
        r.username.toLocaleLowerCase().includes(needle) ||
        (r.displayName ?? '').toLocaleLowerCase().includes(needle) ||
        formatRevision(r.number).includes(needle)), [revisions.data, needle])

    const rows = useMemo<Row[]>(() => {
        const out: Row[] = []
        for (const revision of visible) {
            const open = expanded.has(revision.number)
            out.push({type: 'revision', revision, open})
            if (!open) continue
            const list = files.get(filesKey(revision.number))
            if (list === undefined || list === 'loading') out.push({type: 'note', revision, text: 'Loading files…'})
            else if ('error' in list) out.push({type: 'note', revision, text: list.error})
            else if (list.length === 0) out.push({type: 'note', revision, text: 'No files changed'})
            else for (const file of list) out.push({type: 'file', revision, file})
        }
        return out
    }, [visible, expanded, files, filesKey])

    const selected = selection ?? (visible[0] ? {number: visible[0].number} : undefined)
    const activeIndex = rows.findIndex(row => row.type !== 'note' && row.revision.number === selected?.number &&
        (row.type === 'file' ? row.file.path === selected.path : selected.path === undefined))
    const revision = visible.find(r => r.number === selected?.number)
    const selectedFile = selected?.path ? rows.find((r): r is Extract<Row, {type: 'file'}> => r.type === 'file' && r.revision.number === selected.number && r.file.path === selected.path)?.file : undefined

    // Only the workspace's own branch can say which revisions it has.
    const onOwnBranch = own !== undefined && branch?.id === own.branchId
    const synced = onOwnBranch && status ? status.syncedRevision : 0
    const incoming = onOwnBranch ? status?.newRevisions ?? 0 : 0

    const select = (row: Row | undefined) => {
        if (!row || row.type === 'note') return
        setSelection(row.type === 'file' ? {number: row.revision.number, path: row.file.path} : {number: row.revision.number})
    }

    const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
        const row = rows[activeIndex]
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault()
            let index = activeIndex
            do index += event.key === 'ArrowDown' ? 1 : -1
            while (index >= 0 && index < rows.length && rows[index].type === 'note')
            if (index >= 0 && index < rows.length) select(rows[index])
        } else if (row?.type === 'revision' && (event.key === 'Enter' || (event.key === 'ArrowRight' && !row.open) || (event.key === 'ArrowLeft' && row.open))) {
            event.preventDefault()
            toggle(row.revision.number)
        } else if (row?.type === 'file' && event.key === 'ArrowLeft') {
            event.preventDefault()
            setSelection({number: row.revision.number})
        }
    }

    if (!hasDesktopHost()) return <EmptyState icon="history" title="History is in the desktop app">Open Vertex Desktop to browse revisions.</EmptyState>

    const list = (
        <div className="history-pane">
            <PaneHeader title={branch ? `History of ${branch.name}` : 'History'} count={revisions.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)} disabled={!branch}>
                    <Icon name="refresh" size={15}/>
                </button>
            </PaneHeader>
            {viewing && (
                <div className="viewing-chip">
                    <Icon name="branch" size={13}/>
                    Viewing <b>{viewing.name}</b>
                    {shown && (
                        <button type="button" className="link-button" onClick={() => setParams({}, {replace: true})}>
                            back to {shown.name}
                        </button>
                    )}
                </div>
            )}
            <div className="changes-toolbar">
                <label className="filter">
                    <Icon name="search" size={13}/>
                    <input value={query} onChange={e => setQuery(e.target.value)} placeholder="Search descriptions, people or #revisions"/>
                </label>
            </div>
            {revisions.error && <Banner tone="error">{revisions.error.message}</Banner>}
            {incoming > 0 && (
                <Banner tone="info" icon="download" action={operation ? undefined : {label: 'Sync with server', onClick: () => void sync()}}>
                    {incoming >= 100 ? '99+' : incoming} {incoming === 1 ? 'revision' : 'revisions'} newer than your files.
                </Banner>
            )}
            <div className="history-columns" aria-hidden="true">
                <span/>
                <span>Revision</span>
                <span>Description</span>
                <span>Submitted by</span>
                <span>Date</span>
            </div>
            <div className="changes-list">
                {!branch ? (
                    <EmptyState icon="branch" title="No branch">Pick a project to see its history.</EmptyState>
                ) : revisions.loading && !revisions.data ? (
                    <EmptyState icon="clock" title="Loading revisions…"/>
                ) : visible.length === 0 ? (
                    <EmptyState icon="history" title={needle ? 'No matching revisions' : 'No revisions yet'}>
                        {needle ? 'Try another search.' : 'Submitted revisions show up here.'}
                    </EmptyState>
                ) : (
                    <VirtualList items={rows} rowHeight={ROW_HEIGHT} label="Revisions" activeIndex={activeIndex} onKeyDown={onKeyDown} render={(row, index) => (
                        <HistoryRow row={row} active={index === activeIndex} synced={synced} onSelect={() => select(row)} onToggle={() => toggle(row.revision.number)}/>
                    )}/>
                )}
            </div>
        </div>
    )

    const fresh = revision && synced > 0 && revision.number > synced
    const detail = (
        <DetailTabs label="Revision" tabs={[
            {
                id: 'details', label: 'Details', content: !revision ? (
                    <EmptyState icon="history" title="Select a revision"/>
                ) : selectedFile ? (
                    <FileAtRevision file={selectedFile} revision={revision} inWorkspace={onOwnBranch} onReveal={() => void reveal(selectedFile.deleted ? folderOf(selectedFile.path) : selectedFile.path)}/>
                ) : (
                    <RevisionDetail revision={revision} fresh={Boolean(fresh)} onExpand={expanded.has(revision.number) ? undefined : () => toggle(revision.number)}/>
                ),
            },
            {
                id: 'diff', label: 'Diff', content: <DiffPlaceholder path={selectedFile?.path}
                                                                     detail={selectedFile && revision ? `${selectedFile.deleted ? 'Deleted' : 'Changed'} in ${formatRevision(revision.number)}` : undefined}/>,
            },
        ]}/>
    )

    const available = window.innerWidth - RAIL_WIDTH
    return <SplitPane id="history-half" list={list} initial={Math.max(480, Math.round(available / 2))} max={Math.max(720, available - 280)} detail={detail}/>
}

function HistoryRow({row, active, synced, onSelect, onToggle}: {row: Row; active: boolean; synced: number; onSelect: () => void; onToggle: () => void}) {
    if (row.type === 'note') return <div className="history-row note"><span/><span/><span className="muted">{row.text}</span></div>

    if (row.type === 'file') {
        const file = row.file
        return (
            <div className={`history-row file ${active ? 'active' : ''}`} onClick={onSelect} role="option" aria-selected={active} title={file.path}>
                <span/>
                <span/>
                <span className="history-file">
                    <span className={`change-badge ${file.deleted ? 'deleted' : 'changed'}`}>{file.deleted ? 'D' : '•'}</span>
                    <span className={file.deleted ? 'deleted-name' : ''}>{fileName(file.path)}</span>
                    <small>{folderOf(file.path)}</small>
                </span>
            </div>
        )
    }

    const revision = row.revision
    const here = synced > 0 && revision.number === synced
    const fresh = synced > 0 && revision.number > synced
    const author = revision.displayName ?? revision.username
    const firstLine = revision.message.split('\n')[0]
    return (
        <div className={`history-row revision ${active ? 'active' : ''} ${fresh ? 'fresh' : ''}`} onClick={onSelect} onDoubleClick={onToggle} role="option" aria-selected={active}
             aria-expanded={row.open}>
            <button type="button" className={`twisty ${row.open ? '' : 'collapsed'}`} aria-label={row.open ? 'Hide files' : 'Show files'} onClick={event => {
                event.stopPropagation()
                onToggle()
            }}>
                <Icon name="chevron" size={12}/>
            </button>
            <code className={fresh ? 'new' : ''} title={fresh ? 'Not in your workspace yet: Sync with server downloads it' : undefined}>{formatRevision(revision.number)}</code>
            <span className="history-description" title={revision.message}>
                {firstLine || <em className="muted">No description</em>}
                {here && <em className="here-tag" title="Your files are at this revision">Your files</em>}
            </span>
            <span className="history-author"><Avatar person={{name: author}}/>{author}</span>
            <time title={formatDateTime(revision.createdAt)}>{formatRelativeTime(revision.createdAt)}</time>
        </div>
    )
}

function RevisionDetail({revision, fresh, onExpand}: {revision: Revision; fresh: boolean; onExpand?: () => void}) {
    const author = revision.displayName ?? revision.username
    return (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="commit" size={18}/></span>
                <div>
                    <h2>{formatRevision(revision.number)}</h2>
                    <p className="path">
                        <Avatar person={{name: author}}/> {author} · <time title={formatDateTime(revision.createdAt)}>{formatDateTime(revision.createdAt)}</time>
                    </p>
                </div>
            </header>
            {fresh && <Banner tone="info" icon="download">Not in your workspace yet. Sync with server to download it.</Banner>}
            <p className="revision-message">{revision.message || <em className="muted">No description</em>}</p>
            <dl className="detail-facts">
                <dt>Files</dt>
                <dd>
                    {plural(revision.files, 'file')}
                    {onExpand && <> · <button type="button" className="link-button" onClick={onExpand}>show them</button></>}
                </dd>
                <dt>Submitted by</dt>
                <dd>{author}{revision.displayName ? <span className="muted"> ({revision.username})</span> : null}</dd>
            </dl>
        </article>
    )
}

function FileAtRevision({file, revision, inWorkspace, onReveal}: {file: RevisionFile; revision: Revision; inWorkspace: boolean; onReveal: () => void}) {
    return (
        <article className="detail">
            <header className="detail-header">
                <span className={`change-badge ${file.deleted ? 'deleted' : 'changed'}`}>{file.deleted ? 'D' : '•'}</span>
                <div>
                    <h2>{fileName(file.path)}</h2>
                    <p className="path">{folderOf(file.path) || 'Workspace root'}</p>
                </div>
            </header>
            <dl className="detail-facts">
                <dt>Change</dt>
                <dd>{file.deleted ? 'Deleted' : 'Added or changed'} in {formatRevision(revision.number)}</dd>
                <dt>Revision</dt>
                <dd>{revision.message.split('\n')[0] || <em className="muted">No description</em>}</dd>
                <dt>Path</dt>
                <dd><code>{file.path}</code></dd>
            </dl>
            <div className="detail-actions">
                {inWorkspace && (
                    <button type="button" className="button" onClick={onReveal}>
                        <Icon name="external" size={14}/>
                        Show in file manager
                    </button>
                )}
                <button type="button" className="button" onClick={() => void navigator.clipboard?.writeText(file.path)}>
                    <Icon name="copy" size={14}/>
                    Copy path
                </button>
            </div>
        </article>
    )
}
