import {type ReactNode, useMemo, useState} from 'react'
import {useNavigate} from 'react-router'
import {useSession} from '../../app/session'
import {useProjectWorkspace, useShownBranch, useWorkspace} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, DetailTabs, PaneHeader} from '../../components/ui'
import {call, host} from '../../host/client'
import {useHostEvents, useHostQuery} from '../../host/useHost'
import {formatDateTime, formatRelativeTime, formatRevision, plural} from '../../lib/format'
import {type Arrow, type BranchFlow, type BranchGraph, type BranchNode, type Edge, layoutGraph, type MergeState, NODE_HEIGHT, NODE_WIDTH, type PlacedNode} from './graphLayout'

/**
 * How the project's branches relate, like Perforce's stream graph: each branch under the one it was made from,
 * automatic merge targets and upstreams from other projects, with two arrows between every related pair, one each way.
 * An arrow is green when that merge would go through, red when it would conflict, grey when there's nothing to merge;
 * dashed when it runs by itself after every revision. Select a branch for its details and merges; in the desktop app,
 * double-click switches the workspace to it.
 */
export function BranchesPage() {
    const {project} = useSession()
    const shown = useShownBranch()
    const own = useProjectWorkspace()
    const [reload, setReload] = useState(0)
    const [selected, setSelected] = useState<string>()

    const graph = useHostQuery(
        signal => project
            ? call(host.GET('/api/projects/{projectId}/branches/graph', {params: {path: {projectId: project.id}}, signal}))
            : Promise.resolve(undefined),
        [project?.id, reload],
    )

    // New revisions change what waits to be merged.
    useHostEvents(event => {
        if (event.type === 'workspace.activity' && (event.data as {kind?: string}).kind === 'Submitted') setReload(n => n + 1)
        if (event.type === 'operation.done') setReload(n => n + 1)
    })

    const layout = useMemo(() => (graph.data ? layoutGraph(graph.data) : undefined), [graph.data])

    const branch = graph.data?.branches.find(b => b.id === (selected ?? shown?.id)) ?? graph.data?.branches[0]

    const list = (
        <div className="branches-pane">
            <PaneHeader title="Branches" count={graph.data?.branches.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)} disabled={!project}>
                    <Icon name="refresh" size={15}/>
                </button>
            </PaneHeader>
            {graph.error && <Banner tone="error">{graph.error.message}</Banner>}
            <div className="branch-graph-scroll">
                {!project ? (
                    <EmptyState icon="branch" title="No project">Pick a project in the top bar to see its branches.</EmptyState>
                ) : !layout ? (
                    graph.error ? null : <EmptyState icon="clock" title="Loading branches…"/>
                ) : (
                    <GraphCanvas graph={graph.data!} layout={layout} selected={branch?.id} current={own?.branchId} onSelect={setSelected}/>
                )}
            </div>
            {layout && <GraphLegend/>}
        </div>
    )

    const detail = branch && graph.data ? (
        <DetailTabs label="Branch" tabs={[
            {id: 'details', label: 'Details', content: <BranchDetails graph={graph.data} branch={branch}/>},
            {id: 'merges', label: 'Merges', content: <BranchMerges graph={graph.data} branch={branch}/>},
        ]}/>
    ) : (
        <EmptyState icon="branch" title="Select a branch"/>
    )

    return <SplitPane id="branches" list={list} detail={detail} initial={720} max={1400}/>
}

function GraphCanvas({graph, layout, selected, current, onSelect}: {
    graph: BranchGraph
    layout: ReturnType<typeof layoutGraph>
    selected: string | undefined
    current: string | undefined
    onSelect: (id: string) => void
}) {
    const {switchBranch, status, operation, fail} = useWorkspace()
    const own = useProjectWorkspace()
    const touches = (edge: Edge) => edge.from === selected || edge.to === selected

    const switchTo = (node: BranchNode) => {
        if (!own || node.id === own.branchId || operation) return
        const changes = status?.changes.length ?? 0
        if (changes > 0) fail(`${plural(changes, 'file')} changed here. Submit, stash or revert them before switching branches.`)
        else void switchBranch(node.id)
    }

    const name = (key: string) => graph.branches.find(b => b.id === key)?.name
        ?? graph.upstreams.find(u => `up:${u.upstreamBranchId}` === key)?.upstreamProject
        ?? 'another branch'

    return (
        <div className="branch-graph" style={{width: layout.width, height: layout.height}}>
            <svg width={layout.width} height={layout.height}>
                <defs>
                    {(['ready', 'conflicts', 'idle'] as const).map(tone => (
                        <marker key={tone} id={`graph-arrow-${tone}`} viewBox="0 0 10 10" refX="9" refY="5" markerWidth="8" markerHeight="8" markerUnits="userSpaceOnUse"
                                orient="auto-start-reverse">
                            <path d="M 0 0 L 10 5 L 0 10 z" className={`graph-arrowhead ${tone}`}/>
                        </marker>
                    ))}
                </defs>
                {layout.edges.flatMap(edge => [edge.forward, edge.back].map(arrow => (
                    <g key={arrow.key} className={`graph-arrow ${toneOf(arrow.state)} ${arrow.auto ? 'auto' : ''} ${edge.kind === 'upstream' ? 'upstream' : ''} ${touches(edge) ? 'lit' : ''}`}>
                        <path d={arrow.path} className="graph-arrow-line" markerEnd={`url(#graph-arrow-${toneOf(arrow.state)})`}/>
                        <path d={arrow.path} className="graph-arrow-hit">
                            <title>{describeArrow(arrow, name(arrow.from), name(arrow.to))}</title>
                        </path>
                    </g>
                )))}
            </svg>
            {layout.edges.flatMap(edge => [edge.forward, edge.back].map(arrow => (
                <ArrowPill key={arrow.key} arrow={arrow} lit={touches(edge)} title={describeArrow(arrow, name(arrow.from), name(arrow.to))}/>
            )))}
            {layout.nodes.map(node => node.branch
                ? <BranchNodeView key={node.key} node={node} branch={node.branch} graph={graph} active={node.key === selected} current={node.key === current}
                                  onSelect={() => onSelect(node.key)} onSwitch={() => switchTo(node.branch!)}/>
                : <UpstreamNodeView key={node.key} node={node}/>)}
        </div>
    )
}

type Tone = 'ready' | 'conflicts' | 'idle'

/** Green for a merge that would go through, red for one that would conflict, grey for nothing to do (or not known). */
function toneOf(state: MergeState): Tone {
    return state === 'Ready' ? 'ready' : state === 'Conflicts' ? 'conflicts' : 'idle'
}

function describeState(state: MergeState, pending: number | undefined): string {
    const waiting = pending ? `${plural(pending, 'revision')} waiting` : undefined
    switch (state) {
        case 'Ready':
            return `${waiting ?? 'Changes waiting'}, ready to merge`
        case 'Conflicts':
            return `${waiting ?? 'Changes waiting'}, with conflicts: files changed on both branches`
        case 'UpToDate':
            return 'Up to date: nothing to merge'
        case 'Behind':
            return 'Take in the upstream first: a branch can only send changes up once it has the upstream\'s latest'
        default:
            return waiting ? `${waiting}; not checked for conflicts` : 'Not checked'
    }
}

function describeArrow(arrow: Arrow, from: string, to: string): string {
    return `${from} → ${to}\n${describeState(arrow.state, arrow.pending)}\n${arrow.auto ? 'Merges automatically after every revision' : 'Merged by hand with vx merge'}`
}

/** The count on an arrow with something waiting, in the arrow's color. */
function ArrowPill({arrow, lit, title}: {arrow: Arrow; lit: boolean; title: string}) {
    const tone = toneOf(arrow.state)
    if (tone === 'idle' && !arrow.pending) return null
    const text = arrow.pending ? String(arrow.pending) : tone === 'conflicts' ? '!' : '•'
    return (
        <div className={`edge-pills ${lit ? 'lit' : ''}`} style={{left: arrow.label.x, top: arrow.label.y}}>
            <span className={`edge-pill ${tone}`} title={title}>{text}</span>
        </div>
    )
}

function BranchNodeView({node, branch, graph, active, current, onSelect, onSwitch}: {
    node: PlacedNode
    branch: BranchNode
    graph: BranchGraph
    active: boolean
    current: boolean
    onSelect: () => void
    onSwitch: () => void
}) {
    const parent = graph.branches.find(b => b.id === branch.parentId)
    const waiting = graph.flows.filter(f => f.targetId === branch.id).reduce((sum, f) => sum + f.pending, 0)
    return (
        <button type="button" className={`graph-node project ${active ? 'active' : ''} ${current ? 'current' : ''}`}
                style={{left: node.x, top: node.y, width: NODE_WIDTH, height: NODE_HEIGHT}} onClick={onSelect} onDoubleClick={onSwitch}
                title={`${branch.name}\n${parent ? `Made from ${parent.name} at ${formatRevision(branch.baseRevision)}` : 'Started empty'}${current ? '\nYour workspace is on this branch' : ''}`}>
            <span className="graph-node-name">
                <Icon name="branch" size={13}/>
                <b>{branch.name}</b>
                {current && <em className="you-tag">You</em>}
            </span>
            <small>
                {branch.head > 0 ? formatRevision(branch.head) : 'No revisions'}
                {parent && <> · from {formatRevision(branch.baseRevision)}</>}
                {waiting > 0 && <span className="waiting"> · {waiting} incoming</span>}
            </small>
        </button>
    )
}

function UpstreamNodeView({node}: {node: PlacedNode}) {
    const link = node.upstream!
    return (
        <div className="graph-node upstream" style={{left: node.x, top: node.y, width: NODE_WIDTH, height: NODE_HEIGHT}}
             title={`Upstream from the ${link.upstreamProject} project. Take its new revisions with vx merge upstream.`}>
            <span className="graph-node-name">
                <Icon name="cloud" size={13}/>
                <b>{link.upstreamProject}</b>
            </span>
            <small>
                {link.upstreamBranch} · {link.upstreamHead > 0 ? formatRevision(link.upstreamHead) : 'no revisions'} ·{' '}
                {link.behind > 0 ? <span className="waiting">{link.behind} not taken in</span> : 'all taken in'}
            </small>
        </div>
    )
}

function GraphLegend() {
    return (
        <div className="graph-legend">
            <span><i className="legend-node project"/>project branch</span>
            <span><i className="legend-node upstream"/>upstream branch</span>
            <span><i className="legend-line ready"/>ready to merge</span>
            <span><i className="legend-line conflicts"/>conflicts</span>
            <span><i className="legend-line idle"/>up to date</span>
            <span><i className="legend-line idle"/>manual</span>
            <span><i className="legend-line idle auto"/>automatic</span>
        </div>
    )
}

function BranchDetails({graph, branch}: {graph: BranchGraph; branch: BranchNode}) {
    const {status, switchBranch, operation} = useWorkspace()
    const own = useProjectWorkspace()
    const navigate = useNavigate()
    const shown = useShownBranch()
    const name = (id: string) => graph.branches.find(b => b.id === id)?.name ?? 'another branch'
    const parent = branch.parentId ? graph.branches.find(b => b.id === branch.parentId) : undefined
    const incoming = graph.flows.filter(f => f.targetId === branch.id && f.pending > 0)
    const outgoing = graph.flows.filter(f => f.sourceId === branch.id && f.pending > 0)
    const upstreams = graph.upstreams.filter(u => u.branchId === branch.id)
    const isCurrent = own?.branchId === branch.id
    const changes = status?.changes.length ?? 0
    const children = graph.branches.filter(b => b.parentId === branch.id)

    return (
        <article className="detail">
            <header className="detail-header">
                <span className="detail-icon"><Icon name="branch" size={18}/></span>
                <div>
                    <h2>{branch.name}</h2>
                    <p className="path">{isCurrent ? 'Your workspace is on this branch.' : `Made ${formatRelativeTime(branch.createdAt)}.`}</p>
                </div>
            </header>
            <dl className="detail-facts">
                <dt>Made from</dt>
                <dd>{parent ? <>{parent.name} at {formatRevision(branch.baseRevision)}</> : 'Nothing: it started empty'}</dd>
                <dt>Made</dt>
                <dd>{formatDateTime(branch.createdAt)}</dd>
                <dt>Latest</dt>
                <dd>{branch.head > 0 ? formatRevision(branch.head) : 'No revisions yet'}</dd>
                <dt>Merges into</dt>
                <dd>{branch.mergeTo ? <>{name(branch.mergeTo)} <span className="muted">automatically, after every revision</span></> : 'Nothing automatically'}</dd>
                {children.length > 0 && (
                    <>
                        <dt>Branches made from it</dt>
                        <dd>{children.map(c => c.name).join(', ')}</dd>
                    </>
                )}
                {upstreams.map(u => (
                    <FactPair key={u.upstreamBranchId} label="Upstream">
                        {u.upstreamProject} / {u.upstreamBranch}{' '}
                        <span className="muted">
                            {u.takenRevision != null ? `· took in ${formatRevision(u.takenRevision)}` : '· nothing taken in yet'}
                            {u.behind > 0 ? ` · ${plural(u.behind, 'revision')} behind` : ' · up to date'}
                            {u.readOnly ? ' · read-only here' : ''}
                            {u.pullState === 'Conflicts' && ' · taking it in would conflict'}
                            {u.pushState === 'Ready' && ' · changes ready to send up'}
                            {u.pushState === 'Conflicts' && ' · sending changes up would conflict'}
                        </span>
                    </FactPair>
                ))}
            </dl>

            <h3 className="section-title">Waiting to merge</h3>
            {incoming.length === 0 && outgoing.length === 0 ? (
                <p className="muted">Nothing: this branch and the branches it's related to are in step.</p>
            ) : (
                <ul className="flow-list">
                    {incoming.map(f => <FlowItem key={`in-${f.sourceId}`} flow={f} text={<>{plural(f.pending, 'revision')} from <b>{name(f.sourceId)}</b> not merged in</>} direction="in"
                                                 command={`vx merge ${name(f.sourceId)} --into ${branch.name}`}/>)}
                    {outgoing.map(f => <FlowItem key={`out-${f.targetId}`} flow={f} text={<>{plural(f.pending, 'revision')} not merged into <b>{name(f.targetId)}</b></>} direction="out"
                                                 command={`vx merge ${branch.name} --into ${name(f.targetId)}`}/>)}
                </ul>
            )}

            {own && !isCurrent && changes > 0 && (
                <Banner tone="warning">{plural(changes, 'file')} changed here. Submit, stash or revert them before switching, so nothing is carried between branches.</Banner>
            )}
            <div className="detail-actions">
                {own && !isCurrent && (
                    <button type="button" className="button primary" disabled={changes > 0 || operation !== undefined} onClick={() => void switchBranch(branch.id)}>
                        <Icon name="branch" size={14}/>
                        Switch to {branch.name}
                    </button>
                )}
                <button type="button" className="button" onClick={() => navigate(branch.id === shown?.id ? '/history' : `/history?branch=${branch.id}`)}>
                    <Icon name="history" size={14}/>
                    Show history
                </button>
            </div>
            {own && !isCurrent && <p className="muted">Switching downloads only the files that differ between the branches.</p>}
            <p className="muted">Create, delete and merge branches with <code>vx branch</code> and <code>vx merge</code> for now.</p>
        </article>
    )
}

function FactPair({label, children}: {label: string; children: ReactNode}) {
    return (
        <>
            <dt>{label}</dt>
            <dd>{children}</dd>
        </>
    )
}

function FlowItem({flow, text, direction, command}: {flow: BranchFlow; text: ReactNode; direction: 'in' | 'out'; command: string}) {
    const tone = toneOf(flow.state)
    return (
        <li>
            <span className={`edge-pill ${tone === 'idle' ? 'pending' : tone}`}><Icon name={direction === 'in' ? 'down' : 'up'} size={10}/>{flow.pending}</span>
            <span>
                {text}
                {flow.state === 'Ready' && <span className="muted"> · ready: <code>{command}</code></span>}
                {flow.state === 'Conflicts' && <span className="muted"> · conflicts: <code>{command} --take-source</code> or <code>--keep-target</code></span>}
                {flow.lastMergedRevision != null && <span className="muted"> · last merged at {formatRevision(flow.lastMergedRevision)}</span>}
            </span>
        </li>
    )
}

function BranchMerges({graph, branch}: {graph: BranchGraph; branch: BranchNode}) {
    const name = (id: string) => graph.branches.find(b => b.id === id)?.name ?? 'another branch'
    const merges = graph.merges.filter(m => m.targetBranchId === branch.id || m.sourceBranchId === branch.id)
    if (merges.length === 0) {
        return <EmptyState icon="branch" title="No merges yet">Merges into or out of {branch.name} show up here, newest first.</EmptyState>
    }
    return (
        <ul className="merge-list">
            {merges.map((m, i) => {
                const into = m.targetBranchId === branch.id
                const external = graph.upstreams.find(u => u.upstreamBranchId === m.sourceBranchId)
                const source = external ? `${external.upstreamProject} / ${external.upstreamBranch}` : m.sourceBranch
                return (
                    <li key={`${m.createdAt}-${i}`}>
                        <span className={`edge-pill ${into ? 'pending' : 'auto'}`}>{into ? 'in' : 'out'}</span>
                        <span className="merge-text">
                            <b>{into ? `From ${source}` : `Into ${name(m.targetBranchId)}`}</b>
                            <small>
                                {formatRevision(m.sourceRevision)} → {m.targetRevision != null ? formatRevision(m.targetRevision) : 'no new revision (already had it)'}
                                {' · '}{m.username} · <time title={formatDateTime(m.createdAt)}>{formatRelativeTime(m.createdAt)}</time>
                            </small>
                        </span>
                    </li>
                )
            })}
        </ul>
    )
}
