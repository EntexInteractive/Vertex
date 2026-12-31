import {type PointerEvent as ReactPointerEvent, type ReactNode, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState} from 'react'
import {useNavigate} from 'react-router'
import {useSession} from '../../app/session'
import {useShell} from '../../app/shell'
import {useProjectWorkspace, useShownBranch, useWorkspace} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, DetailTabs, PaneHeader, RefreshButton} from '../../components/ui'
import {call, host} from '../../host/client'
import {useHostEvents, useHostQuery} from '../../host/useHost'
import {formatDateTime, formatRelativeTime, formatRevision, plural} from '../../lib/format'
import {CREATE_BRANCH_DENIED, MERGE_DENIED, useCanCreateBranch, useCanMerge} from './canCreateBranch'
import {MergeDialog, type MergePlan} from './MergeDialog'
import {UpstreamDialog} from './UpstreamDialog'
import {useSwitchBranch} from './useSwitchBranch'
import {type Arrow, type BranchFlow, type BranchGraph, type BranchNode, type Edge, type Layout, layoutGraph, type MergeState, NODE_HEIGHT, NODE_WIDTH, type PlacedNode, type UpstreamLink} from './graphLayout'

const MIN_ZOOM = 0.25
const MAX_ZOOM = 1.5

function rememberedFilter(projectId: string | undefined): string {
    try {
        return projectId ? localStorage.getItem(`vertex.branchFilter.${projectId}`) ?? '' : ''
    } catch {
        return ''
    }
}

function rememberFilter(projectId: string | undefined, filter: string) {
    if (!projectId) return
    try {
        if (filter) localStorage.setItem(`vertex.branchFilter.${projectId}`, filter)
        else localStorage.removeItem(`vertex.branchFilter.${projectId}`)
    } catch {
        // Only the filter is lost.
    }
}

/**
 * How the project's branches relate, like Perforce's stream graph: each branch under the one it was made from,
 * automatic merge targets and upstreams from other projects, with two arrows between every related pair, one each way.
 * An arrow is green when that merge would go through, red when it would conflict, grey when there's nothing to merge;
 * solid when it runs by itself after every revision, dashed when it's merged by hand. The graph takes most of the window and sits in its middle; drag
 * to pan, Ctrl+wheel or the buttons to zoom, and filter by name in big projects (matches keep their ancestors). Select
 * a branch for its details and merges; in the desktop app, double-click switches the workspace to it.
 */
export function BranchesPage() {
    const {project, reloadBranches} = useSession()
    const [merge, setMerge] = useState<MergePlan[]>()
    const shown = useShownBranch()
    const own = useProjectWorkspace()
    const {openDialog} = useShell()
    const canCreate = useCanCreateBranch()
    const [reload, setReload] = useState(0)
    const [selected, setSelected] = useState<string>()
    // The filter is remembered per project; switching projects shows that project's.
    const [typed, setTyped] = useState<{projectId: string | undefined; value: string}>(() => ({projectId: project?.id, value: rememberedFilter(project?.id)}))
    const filter = typed.projectId === project?.id ? typed.value : rememberedFilter(project?.id)
    const setFilter = (value: string) => {
        setTyped({projectId: project?.id, value})
        rememberFilter(project?.id, value)
    }

    const graph = useHostQuery(
        signal => project
            ? call(host.GET('/api/projects/{projectId}/branches/graph', {params: {path: {projectId: project.id}}, signal}))
            : Promise.resolve(undefined),
        [project?.id, reload],
    )

    // New revisions change what waits to be merged; a new branch changes the graph.
    useHostEvents(event => {
        if (event.type === 'workspace.activity' && (event.data as {kind?: string}).kind === 'Submitted') setReload(n => n + 1)
        if (event.type === 'operation.done') setReload(n => n + 1)
    })
    // A branch created here or elsewhere in the app reloads the session's branch list; redraw with it.
    const {branches} = useSession()
    const branchCount = useRef(branches.length)
    useEffect(() => {
        if (branchCount.current === branches.length) return
        branchCount.current = branches.length
        setReload(n => n + 1)
    }, [branches.length])

    const layout = useMemo(() => (graph.data ? layoutGraph(graph.data, filter) : undefined), [graph.data, filter])

    const branch = graph.data?.branches.find(b => b.id === (selected ?? shown?.id)) ?? graph.data?.branches[0]

    const filtering = filter.trim().length > 0
    const list = (
        <div className="branches-pane">
            <PaneHeader title="Branches" count={layout ? (filtering ? `${layout.shown} of ${layout.total}` : layout.total) : undefined}>
                <RefreshButton loading={graph.loading} disabled={!project} onClick={() => setReload(n => n + 1)}/>
                <button type="button" className="button small primary" disabled={!project || !canCreate} title={canCreate ? 'Make a branch, like vx branch' : CREATE_BRANCH_DENIED}
                        onClick={() => openDialog('new-branch', branch?.id)}>
                    <Icon name="plus" size={13}/>
                    New branch
                </button>
            </PaneHeader>
            <div className="changes-toolbar">
                <label className="filter">
                    <Icon name="search" size={13}/>
                    <input value={filter} onChange={e => setFilter(e.target.value)} placeholder="Filter branches by name"
                           onKeyDown={e => {
                               if (e.key === 'Escape') setFilter('')
                           }}/>
                    {filtering && (
                        <button type="button" className="icon-button" aria-label="Clear the filter" title="Clear (Esc)" onClick={() => setFilter('')}>
                            <Icon name="close" size={12}/>
                        </button>
                    )}
                </label>
            </div>
            {graph.error && <Banner tone="error">{graph.error.message}</Banner>}
            {project && layout && layout.shown > 0 ? (
                <GraphCanvas key={project.id} graph={graph.data!} layout={layout} selected={branch?.id} current={own?.branchId} onSelect={setSelected}/>
            ) : (
                <div className="branch-graph-scroll">
                    {!project ? (
                        <EmptyState icon="branch" title="No project">Pick a project in the top bar to see its branches.</EmptyState>
                    ) : !layout ? (
                        graph.error ? null : <EmptyState icon="clock" title="Loading branches…"/>
                    ) : (
                        <EmptyState icon="search" title="No matching branches">No branch name contains “{filter.trim()}”.</EmptyState>
                    )}
                </div>
            )}
            {layout && <GraphLegend/>}
        </div>
    )

    const detail = branch && graph.data ? (
        <DetailTabs label="Branch" tabs={[
            {id: 'details', label: 'Details', content: <BranchDetails graph={graph.data} branch={branch} onMerge={setMerge} onChanged={() => {
                setReload(n => n + 1)
                reloadBranches()
            }}/>},
            {id: 'merges', label: 'Merges', content: <BranchMerges graph={graph.data} branch={branch}/>},
        ]}/>
    ) : (
        <EmptyState icon="branch" title="Select a branch"/>
    )

    return (
        <>
            <SplitPane id="branches" list={list} detail={detail} fixed="detail" initial={380} min={300} max={640}/>
            {merge && <MergeDialog plans={merge} onClose={() => setMerge(undefined)} onMerged={() => setReload(n => n + 1)}/>}
        </>
    )
}

function clampZoom(zoom: number): number {
    return Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, Math.round(zoom * 100) / 100))
}

/**
 * The graph in its own scrolling pane, centred while it fits. Drag the background to pan, Ctrl+wheel to zoom around
 * the pointer, or use the zoom buttons in the corner.
 */
function GraphCanvas({graph, layout, selected, current, onSelect}: {
    graph: BranchGraph
    layout: Layout
    selected: string | undefined
    current: string | undefined
    onSelect: (id: string) => void
}) {
    const {operation} = useWorkspace()
    const own = useProjectWorkspace()
    const {ask, dialog} = useSwitchBranch()
    const touches = (edge: Edge) => edge.from === selected || edge.to === selected
    const scroller = useRef<HTMLDivElement>(null)
    const [zoom, setZoom] = useState(1)
    // Where to keep still while zooming: a graph point and where it is in the pane.
    const anchor = useRef<{x: number; y: number; px: number; py: number} | null>(null)
    const zoomRef = useRef(zoom)
    useLayoutEffect(() => {
        zoomRef.current = zoom
    }, [zoom])

    const zoomTo = useCallback((next: number, px?: number, py?: number) => {
        const element = scroller.current
        const z = zoomRef.current
        const target = clampZoom(next)
        if (!element || target === z) return
        const x = px ?? element.clientWidth / 2
        const y = py ?? element.clientHeight / 2
        anchor.current = {x: (element.scrollLeft + x) / z, y: (element.scrollTop + y) / z, px: x, py: y}
        setZoom(target)
    }, [])

    const fit = () => {
        const element = scroller.current
        if (!element) return
        zoomTo(Math.min(1, (element.clientWidth - 24) / layout.width, (element.clientHeight - 24) / layout.height))
    }

    // Ctrl+wheel zooms around the pointer. React's wheel listener is passive, so this one is added by hand.
    useEffect(() => {
        const element = scroller.current
        if (!element) return
        const onWheel = (event: WheelEvent) => {
            if (!event.ctrlKey && !event.metaKey) return
            event.preventDefault()
            const box = element.getBoundingClientRect()
            zoomTo(zoomRef.current * (event.deltaY < 0 ? 1.1 : 1 / 1.1), event.clientX - box.left, event.clientY - box.top)
        }
        element.addEventListener('wheel', onWheel, {passive: false})
        return () => element.removeEventListener('wheel', onWheel)
    }, [zoomTo])

    useLayoutEffect(() => {
        const element = scroller.current
        const point = anchor.current
        if (!element || !point) return
        anchor.current = null
        element.scrollLeft = point.x * zoom - point.px
        element.scrollTop = point.y * zoom - point.py
    }, [zoom])

    // On opening, bring the selected or current branch into the middle of the view.
    const centred = useRef(false)
    useLayoutEffect(() => {
        const element = scroller.current
        if (centred.current || !element) return
        centred.current = true
        const node = layout.nodes.find(n => n.key === (selected ?? current))
        if (!node) return
        element.scrollLeft = node.x + NODE_WIDTH / 2 - element.clientWidth / 2
        element.scrollTop = node.y + NODE_HEIGHT / 2 - element.clientHeight / 2
    }, [layout, selected, current])

    // Drag the background to pan.
    const pan = (event: ReactPointerEvent<HTMLDivElement>) => {
        const element = scroller.current
        if (!element || event.button !== 0 || (event.target as Element).closest('.graph-node, .edge-pill')) return
        const start = {x: event.clientX, y: event.clientY, left: element.scrollLeft, top: element.scrollTop}
        const target = event.currentTarget
        target.setPointerCapture(event.pointerId)
        target.classList.add('panning')
        const move = (e: PointerEvent) => {
            element.scrollLeft = start.left - (e.clientX - start.x)
            element.scrollTop = start.top - (e.clientY - start.y)
        }
        const up = () => {
            target.classList.remove('panning')
            target.removeEventListener('pointermove', move)
            target.removeEventListener('pointerup', up)
            target.removeEventListener('pointercancel', up)
        }
        target.addEventListener('pointermove', move)
        target.addEventListener('pointerup', up)
        target.addEventListener('pointercancel', up)
    }

    const switchTo = (node: BranchNode) => {
        if (!own || node.id === own.branchId || operation) return
        ask(node.id, node.name)
    }

    const name = (key: string) => graph.branches.find(b => b.id === key)?.name
        ?? graph.upstreams.find(u => `up:${u.upstreamBranchId}` === key)?.upstreamProject
        ?? 'another branch'

    // Lit arrows (the selected branch's) last, so they're drawn on top.
    const arrows = layout.edges.flatMap(edge => [edge.forward, edge.back].map(arrow => ({edge, arrow, lit: touches(edge)})))
        .sort((a, b) => Number(a.lit) - Number(b.lit))

    return (
        <div className="branch-graph-frame">
            <div className="branch-graph-scroll" ref={scroller}>
                <div className="branch-graph-stage" style={{width: layout.width * zoom, height: layout.height * zoom}} onPointerDown={pan}>
                    <div className="branch-graph" style={{width: layout.width, height: layout.height, transform: `scale(${zoom})`}}>
                        <svg width={layout.width} height={layout.height}>
                            {arrows.map(({edge, arrow, lit}) => {
                                const tone = toneOf(arrow.state)
                                return (
                                    <g key={arrow.key} className={`graph-arrow ${tone} ${arrow.auto ? 'auto' : ''} ${edge.kind === 'upstream' ? 'upstream' : ''} ${lit ? 'lit' : ''}`}>
                                        <path d={arrow.path} className="graph-arrow-line"/>
                                        <path d={arrow.head} className="graph-arrowhead"/>
                                        <path d={arrow.path} className="graph-arrow-hit">
                                            <title>{describeArrow(arrow, name(arrow.from), name(arrow.to))}</title>
                                        </path>
                                    </g>
                                )
                            })}
                        </svg>
                        {arrows.map(({arrow, lit}) => (
                            <ArrowPill key={arrow.key} arrow={arrow} lit={lit} title={describeArrow(arrow, name(arrow.from), name(arrow.to))}/>
                        ))}
                        {layout.nodes.map(node => node.branch
                            ? <BranchNodeView key={node.key} node={node} branch={node.branch} graph={graph} active={node.key === selected} current={node.key === current}
                                              onSelect={() => onSelect(node.key)} onSwitch={() => switchTo(node.branch!)}/>
                            : <UpstreamNodeView key={node.key} node={node}/>)}
                    </div>
                    {dialog}
                </div>
            </div>
            <div className="zoom-controls" role="group" aria-label="Zoom">
                <button type="button" className="icon-button" title="Zoom out (Ctrl+wheel)" aria-label="Zoom out" onClick={() => zoomTo(zoom / 1.2)} disabled={zoom <= MIN_ZOOM}>
                    <Icon name="zoom-out" size={15}/>
                </button>
                <button type="button" className="zoom-level" title="Actual size" onClick={() => zoomTo(1)}>{Math.round(zoom * 100)}%</button>
                <button type="button" className="icon-button" title="Zoom in (Ctrl+wheel)" aria-label="Zoom in" onClick={() => zoomTo(zoom * 1.2)} disabled={zoom >= MAX_ZOOM}>
                    <Icon name="zoom-in" size={15}/>
                </button>
                <button type="button" className="icon-button" title="Fit the graph in the pane" aria-label="Fit" onClick={fit}>
                    <Icon name="fit" size={14}/>
                </button>
            </div>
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
        <button type="button" className={`graph-node project ${active ? 'active' : ''} ${current ? 'current' : ''} ${node.dim ? 'dim' : ''}`}
                style={{left: node.x, top: node.y, width: NODE_WIDTH, height: NODE_HEIGHT}} onClick={onSelect} onDoubleClick={onSwitch}
                title={`${branch.name}\n${parent ? `Made from ${parent.name} at ${formatRevision(branch.baseRevision)}` : 'Started empty'}${current ? '\nYour workspace is on this branch' : ''}${node.dim ? '\nShown to connect the matches to the root' : ''}`}>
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
                {link.behind > 0 ? <span className="waiting">{link.behind} not taken in</span> : link.takenRevision == null ? <span className="waiting">not taken in yet</span> : 'all taken in'}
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
            <span><i className="legend-line idle"/>nothing to merge</span>
            <span><i className="legend-line idle manual"/>by hand</span>
            <span><i className="legend-line idle"/>automatic</span>
            <span className="legend-hint">Drag to pan · Ctrl+wheel to zoom · double-click to switch</span>
        </div>
    )
}

function BranchDetails({graph, branch, onMerge, onChanged}: {graph: BranchGraph; branch: BranchNode; onMerge: (plans: MergePlan[]) => void; onChanged: () => void}) {
    const {project} = useSession()
    const canMerge = useCanMerge()
    const {status, operation} = useWorkspace()
    const own = useProjectWorkspace()
    const {ask, dialog} = useSwitchBranch()
    const navigate = useNavigate()
    const shown = useShownBranch()
    const {openDialog} = useShell()
    const canCreate = useCanCreateBranch()
    const name = (id: string) => graph.branches.find(b => b.id === id)?.name ?? 'another branch'
    const parent = branch.parentId ? graph.branches.find(b => b.id === branch.parentId) : undefined
    const incoming = graph.flows.filter(f => f.targetId === branch.id && f.pending > 0)
    const outgoing = graph.flows.filter(f => f.sourceId === branch.id && f.pending > 0)
    const upstreams = graph.upstreams.filter(u => u.branchId === branch.id)
    const [editingUpstream, setEditingUpstream] = useState(false)
    // A branch just linked has to take the upstream in even when the upstream has no revisions of its own.
    const upstreamFlows = upstreams.filter(u => u.behind > 0 || (u.takenRevision == null && u.upstreamHead > 0))
    const isCurrent = own?.branchId === branch.id
    const changes = status?.changes.length ?? 0
    const children = graph.branches.filter(b => b.parentId === branch.id)
    // Everything waiting to come in: related branches with revisions it doesn't have, and upstreams it's behind.
    const incomingPlans: MergePlan[] = project ? [
        ...incoming.map(f => flowPlan(f, project.id, name)),
        ...upstreamFlows.map(u => ({
            source: {id: u.upstreamBranchId, name: `${u.upstreamProject}/${u.upstreamBranch}`, projectId: u.upstreamProjectId},
            target: {id: branch.id, name: branch.name, projectId: project.id},
            pending: u.behind,
            state: u.pullState,
        })),
    ] : []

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
<dd><AutoMergeEditor graph={graph} branch={branch} onChanged={onChanged}/></dd>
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
                            {u.behind > 0 ? ` · ${plural(u.behind, 'revision')} behind` : u.takenRevision != null ? ' · up to date' : ''}
                            {u.readOnly ? ' · read-only here' : ''}
                            {u.paths && u.paths.length > 0 && ` · owns ${u.paths.join(', ')}`}
                            {u.pullState === 'Conflicts' && ' · taking it in would conflict'}
                            {u.pushState === 'Ready' && ' · changes ready to send up'}
                            {u.pushState === 'Conflicts' && ' · sending changes up would conflict'}
                        </span>{' '}
                        {canCreate && <button type="button" className="link-button" onClick={() => setEditingUpstream(true)}>Edit…</button>}
                    </FactPair>
                ))}
                {upstreams.length === 0 && canCreate && (
                    <FactPair label="Upstream">
                        None <button type="button" className="link-button" title="Take files from another project's branch, like vx upstream set"
                                     onClick={() => setEditingUpstream(true)}>Link one…</button>
                    </FactPair>
                )}
            </dl>

            <h3 className="section-title">Waiting to merge</h3>
            {!canMerge && (incomingPlans.length > 0 || outgoing.length > 0) && <p className="muted">{MERGE_DENIED}</p>}
            {incoming.length === 0 && outgoing.length === 0 && upstreamFlows.length === 0 ? (
                <p className="muted">Nothing: this branch and the branches it's related to are in step.</p>
            ) : (
                <ul className="flow-list">
                    {upstreamFlows.map(u => <FlowItem key={`up-${u.upstreamBranchId}`} flow={upstreamFlow(u)} text={u.takenRevision == null
                        ? <>The files of <b>{u.upstreamProject}/{u.upstreamBranch}</b> not taken in yet</>
                        : <>{plural(u.behind, 'revision')} from <b>{u.upstreamProject}/{u.upstreamBranch}</b> not taken in</>} direction="in"
                                                      command={`vx merge ${u.upstreamProject}/${u.upstreamBranch} --into ${branch.name}`}/>)}
                    {incoming.map(f => <FlowItem key={`in-${f.sourceId}`} flow={f} text={<>{plural(f.pending, 'revision')} from <b>{name(f.sourceId)}</b> not merged in</>} direction="in"
                                                 command={`vx merge ${name(f.sourceId)} --into ${branch.name}`}/>)}
                    {outgoing.map(f => <FlowItem key={`out-${f.targetId}`} flow={f} text={<>{plural(f.pending, 'revision')} not merged into <b>{name(f.targetId)}</b></>} direction="out"
                                                 command={`vx merge ${branch.name} --into ${name(f.targetId)}`}/>)}
                </ul>
            )}

            {own && !isCurrent && changes > 0 && (
                <Banner tone="warning">{plural(changes, 'file')} changed here. Switching asks whether to bring them along, stash them or shelve them.</Banner>
            )}
            <div className="detail-actions">
                {incomingPlans.length > 0 && (
                    <button type="button" className="button primary" disabled={!canMerge} title={canMerge ? `Review and merge what waits to come into ${branch.name}` : MERGE_DENIED}
                            onClick={() => onMerge(incomingPlans)}>
                        <Icon name="download" size={14}/>
                        Merge incoming changes
                    </button>
                )}
                {own && !isCurrent && (
                    <button type="button" className={`button ${incomingPlans.length > 0 ? '' : 'primary'}`} disabled={operation !== undefined} onClick={() => ask(branch.id, branch.name)}>
                        <Icon name="branch" size={14}/>
                        Switch to {branch.name}
                    </button>
                )}
                <button type="button" className="button" onClick={() => navigate(branch.id === shown?.id ? '/history' : `/history?branch=${branch.id}`)}>
                    <Icon name="history" size={14}/>
                    Show history
                </button>
                <button type="button" className="button" disabled={!canCreate} title={canCreate ? undefined : CREATE_BRANCH_DENIED} onClick={() => openDialog('new-branch', branch.id)}>
                    <Icon name="plus" size={14}/>
                    New branch from here
                </button>
            </div>
            {own && !isCurrent && <p className="muted">Switching downloads only the files that differ between the branches.</p>}
            {dialog}
            {editingUpstream && project && (
                <UpstreamDialog key={branch.id} projectId={project.id} branch={branch} link={upstreams[0]} onClose={() => setEditingUpstream(false)} onChanged={onChanged}/>
            )}
            <p className="muted">Delete branches with <code>vx branch delete</code> for now.</p>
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

/** What an upstream has waiting for its branch, as a flow like the ones between the project's own branches. */
function upstreamFlow(link: UpstreamLink): BranchFlow {
    return {sourceId: link.upstreamBranchId, targetId: link.branchId, lastMergedRevision: link.takenRevision, pending: link.behind, state: link.pullState}
}

function flowPlan(flow: BranchFlow, projectId: string, name: (id: string) => string): MergePlan {
    return {
        source: {id: flow.sourceId, name: name(flow.sourceId), projectId},
        target: {id: flow.targetId, name: name(flow.targetId), projectId},
        pending: flow.pending,
        state: flow.state,
    }
}

/**
 * The branch this one merges into after every revision (`vx branch --merge-to`), changeable by people with manage
 * access. Picking one that would merge in a loop is refused by the server with a message saying so.
 */
function AutoMergeEditor({graph, branch, onChanged}: {graph: BranchGraph; branch: BranchNode; onChanged: () => void}) {
    const {project} = useSession()
    const canManage = useCanCreateBranch()
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const name = (id: string) => graph.branches.find(b => b.id === id)?.name ?? 'another branch'

    if (!canManage || !project) {
        return branch.mergeTo
            ? <>{name(branch.mergeTo)} <span className="muted">automatically, after every revision</span></>
            : <>Nothing automatically</>
    }

    const change = async (value: string) => {
        setBusy(true)
        setError(undefined)
        try {
            await call(host.PUT('/api/projects/{projectId}/branches/{branchId}/merge-to', {
                params: {path: {projectId: project.id, branchId: branch.id}},
                body: {mergeToId: value || null},
            }))
            onChanged()
        } catch (e) {
            setError(e instanceof Error ? e.message : String(e))
        } finally {
            setBusy(false)
        }
    }

    return (
        <div className="auto-merge">
            <select className="grant-level" value={branch.mergeTo ?? ''} disabled={busy} onChange={e => void change(e.target.value)}
                    title="Every revision on this branch is merged on into the chosen one, like vx branch --merge-to">
                <option value="">Nothing automatically</option>
                {graph.branches.filter(b => b.id !== branch.id).sort((a, b) => a.name.localeCompare(b.name)).map(b => (
                    <option key={b.id} value={b.id}>{b.name}</option>
                ))}
            </select>
            {branch.mergeTo && <span className="muted"> after every revision</span>}
            {error && <span className="auto-merge-error">{error}</span>}
        </div>
    )
}

function FlowItem({flow, text, direction, command}: {flow: BranchFlow; text: ReactNode; direction: 'in' | 'out'; command: string}) {
    const tone = toneOf(flow.state)
    return (
        <li>
            <span className={`edge-pill ${tone === 'idle' ? 'pending' : tone}`}><Icon name={direction === 'in' ? 'down' : 'up'} size={10}/>{flow.pending || ''}</span>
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
