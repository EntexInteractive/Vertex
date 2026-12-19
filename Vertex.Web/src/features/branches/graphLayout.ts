import type {HostSchemas} from '../../host/client'

export type BranchGraph = HostSchemas['BranchGraphDto']
export type BranchNode = HostSchemas['BranchNodeDto']
export type BranchFlow = HostSchemas['BranchFlowDto']
export type UpstreamLink = HostSchemas['UpstreamLinkDto']
export type MergeState = HostSchemas['VMergeState']

export const NODE_WIDTH = 176
export const NODE_HEIGHT = 56
/** One column per leaf: the node plus a gutter that merge arrows run down. */
const COLUMN = 216
const GUTTER = COLUMN - NODE_WIDTH
const PAD_X = 40
const PAD_Y = 32
/** The least room between two rows, and the margin above and below the channels arrows cross it in. */
const MIN_BAND = 84
const BAND_MARGIN = 16
/** Half the distance between the two arrows of a pair, and the room one pair takes in a channel. */
const LANE = 5
const CHANNEL = 2 * LANE + 7
/** Corner radius of the arrows' turns. */
const RADIUS = 7
/** The arrowhead: length along the arrow and half its width. */
const HEAD_LENGTH = 9
const HEAD_HALF = 4.5
/** The most a parent's outgoing arrows may be spread apart at its bottom edge. */
const PORT_SPACING = 28

export type Point = {x: number; y: number}

export type PlacedNode = {
    key: string
    x: number
    y: number
    branch?: BranchNode
    upstream?: UpstreamLink
    /** Shown only to connect a match to the root while filtering, not a match itself. */
    dim?: boolean
}

/**
 * One direction of changes between two branches, drawn as its own arrow: what `vx merge` from `from` into `to` would do
 * now, how many revisions wait, and whether it runs by itself after every revision (a merge target).
 */
export type Arrow = {
    key: string
    /** The source node's key. */
    from: string
    /** The target node's key. */
    to: string
    /** The line, ending where the head starts. */
    path: string
    /** The arrowhead, a closed triangle whose tip touches the target's border. */
    head: string
    /** Where the arrow's pill goes. */
    label: Point
    state: MergeState
    /** Revisions waiting to go this way, when known. */
    pending?: number
    auto: boolean
}

/** Two related nodes: made from (parent and child), merge target, or upstream, with one arrow each way. */
export type Edge = {
    key: string
    kind: 'parent' | 'mergeTo' | 'upstream'
    from: string
    to: string
    /** `from` into `to`: parent into child, branch into its merge target, upstream into the branch. */
    forward: Arrow
    /** `to` into `from`. */
    back: Arrow
}

export type Layout = {nodes: PlacedNode[]; edges: Edge[]; width: number; height: number; shown: number; total: number}

/**
 * The branches to draw for a filter: every branch whose name contains it, plus each one's ancestors up to the root so
 * the tree stays connected (those are drawn dimmed). Without a filter, every branch.
 */
export function visibleBranches(graph: BranchGraph, filter: string): {visible: Set<string>; dim: Set<string>} | undefined {
    const needle = filter.trim().toLocaleLowerCase()
    if (!needle) return undefined
    const byId = new Map(graph.branches.map(b => [b.id, b]))
    const visible = new Set<string>()
    const dim = new Set<string>()
    for (const branch of graph.branches) {
        if (!branch.name.toLocaleLowerCase().includes(needle)) continue
        visible.add(branch.id)
        dim.delete(branch.id)
        let parent = branch.parentId ? byId.get(branch.parentId) : undefined
        while (parent && !visible.has(parent.id)) {
            visible.add(parent.id)
            dim.add(parent.id)
            parent = parent.parentId ? byId.get(parent.parentId) : undefined
        }
    }
    return {visible, dim}
}

type Box = {x: number; y: number; row: number}
type Side = 'left' | 'right'

/**
 * Lays the branches out as a tree from the top, like Perforce's stream graph: each branch below the one it was made
 * from, siblings left to right by age, parents centred over their children; upstreams from other projects in a row
 * above. Every related pair gets two arrows, one each way, routed at right angles with rounded corners:
 *
 * - parent and child: from the parent's bottom edge down into a channel between the rows, across, and down into the
 *   child's top. A parent's arrows leave its bottom edge spread apart, and each child gets its own channel (the
 *   nearest child the lowest one), so arrows of different children never run on top of each other;
 * - merge targets: from the source's side into the gutter between columns, along a channel between the rows, and up or
 *   down the target's gutter into its side;
 * - the two arrows of a pair run on either side of one route, so they never cross or touch.
 *
 * The rows grow to fit the channels they need. `filter` limits the branches as `visibleBranches` describes.
 */
export function layoutGraph(graph: BranchGraph, filter = ''): Layout {
    const only = visibleBranches(graph, filter)
    const branches = only ? graph.branches.filter(b => only.visible.has(b.id)) : graph.branches
    const byId = new Map(branches.map(b => [b.id, b]))
    const children = new Map<string, BranchNode[]>()
    const roots: BranchNode[] = []
    for (const branch of branches) {
        if (branch.parentId && byId.has(branch.parentId)) {
            const list = children.get(branch.parentId) ?? []
            list.push(branch)
            children.set(branch.parentId, list)
        } else {
            roots.push(branch)
        }
    }
    const byAge = (a: BranchNode, b: BranchNode) => a.createdAt - b.createdAt || a.name.localeCompare(b.name)
    roots.sort(byAge)
    for (const list of children.values()) list.sort(byAge)

    // A branch made from another inherits its upstream: draw the link only where it starts, not on every descendant.
    const links = graph.upstreams.filter(link => {
        if (!byId.has(link.branchId)) return false
        const parent = byId.get(link.branchId)?.parentId
        return !parent || !graph.upstreams.some(other => other.branchId === parent && other.upstreamBranchId === link.upstreamBranchId)
    })
    const upstreamRow = links.length > 0 ? 1 : 0

    // Columns: leaves left to right, parents centred over their children.
    const slots = new Map<string, {slot: number; depth: number}>()
    let next = 0
    const place = (branch: BranchNode, depth: number, seen: Set<string>): number => {
        seen.add(branch.id)
        const kids = (children.get(branch.id) ?? []).filter(k => !seen.has(k.id))
        let slot: number
        if (kids.length === 0) {
            slot = next++
        } else {
            const placed = kids.map(k => place(k, depth + 1, seen))
            slot = (placed[0] + placed[placed.length - 1]) / 2
        }
        slots.set(branch.id, {slot, depth: depth + upstreamRow})
        return slot
    }
    const seen = new Set<string>()
    for (const root of roots) place(root, 0, seen)

    const columnX = (slot: number) => PAD_X + slot * COLUMN

    // Upstream nodes: one per upstream branch, over the first branch it feeds, never overlapping the one to its left.
    const upstreams = new Map<string, UpstreamLink[]>()
    for (const link of links) {
        const list = upstreams.get(link.upstreamBranchId) ?? []
        list.push(link)
        upstreams.set(link.upstreamBranchId, list)
    }
    const upstreamX = new Map<string, number>()
    let lastX = -Infinity
    for (const [id, list] of [...upstreams.entries()]
        .map(([id, list]) => [id, list, Math.min(...list.map(l => columnX(slots.get(l.branchId)?.slot ?? 0)))] as const)
        .sort((a, b) => a[2] - b[2])
        .map(([id, list, x]) => [id, {list, x}] as const)) {
        const x = Math.max(list.x, lastX + COLUMN)
        lastX = x
        upstreamX.set(id, x)
    }

    // Each row's band (the room below it) must fit the channels crossing it; count them before placing rows.
    const rows = Math.max(0, ...[...slots.values()].map(s => s.depth)) + 1
    const childChannels = new Array<number>(rows).fill(0)
    const mergeChannels = new Array<number>(rows).fill(0)
    const xOf = (key: string): number => key.startsWith('up:') ? upstreamX.get(key.slice(3)) ?? PAD_X : columnX(slots.get(key)?.slot ?? 0)
    const rowOf = (key: string): number => key.startsWith('up:') ? 0 : slots.get(key)?.depth ?? 0

    for (const [parentId, kids] of children) {
        const row = rowOf(parentId)
        const center = xOf(parentId) + NODE_WIDTH / 2
        const ports = portsFor(center, kids.length)
        let left = 0
        let right = 0
        kids.forEach((kid, index) => {
            const dx = xOf(kid.id) + NODE_WIDTH / 2 - ports[index]
            if (dx < -0.5) left++
            else if (dx > 0.5) right++
        })
        childChannels[row] = Math.max(childChannels[row], left, right)
    }

    type MergePlan = {key: string; from: string; to: string; band: number; channel: number; kind: 'mergeTo' | 'upstream'}
    const merges: MergePlan[] = []
    const planMerge = (key: string, from: string, to: string, kind: MergePlan['kind']) => {
        const band = rowOf(to) >= rowOf(from) ? rowOf(from) : rowOf(from) - 1
        merges.push({key, from, to, band: Math.max(0, band), channel: mergeChannels[Math.max(0, band)]++, kind})
    }
    for (const branch of branches) {
        if (!branch.mergeTo || branch.mergeTo === branch.parentId || !byId.has(branch.mergeTo) || byId.get(branch.mergeTo)?.parentId === branch.id) continue
        if (!needsBand(branch.id, branch.mergeTo)) continue
        planMerge(`m:${branch.id}`, branch.id, branch.mergeTo, 'mergeTo')
    }
    // Upstreams feeding the first project row come straight down; deeper ones are routed like merges.
    const upstreamTop: UpstreamLink[] = []
    for (const link of links) {
        if (rowOf(link.branchId) === upstreamRow && !hasParentShown(link.branchId)) upstreamTop.push(link)
        else planMerge(`u:${link.upstreamBranchId}:${link.branchId}`, `up:${link.upstreamBranchId}`, link.branchId, 'upstream')
    }
    if (upstreamRow) childChannels[0] = Math.max(childChannels[0], upstreamTop.filter(l => Math.abs(xOf(`up:${l.upstreamBranchId}`) - xOf(l.branchId)) > 0.5).length)

    function hasParentShown(id: string): boolean {
        const parent = byId.get(id)?.parentId
        return parent !== undefined && parent !== null && byId.has(parent)
    }

    // Two nodes in neighbouring columns of one row, or one column, need no channel.
    function needsBand(from: string, to: string): boolean {
        const sameRow = rowOf(from) === rowOf(to)
        const gap = Math.abs(xOf(from) - xOf(to))
        return !((sameRow && Math.abs(gap - COLUMN) < 1) || gap < 1)
    }

    const bandHeight = (row: number) => Math.max(MIN_BAND, 2 * BAND_MARGIN + CHANNEL * (mergeChannels[row] + childChannels[row]))
    const rowY: number[] = []
    let y = PAD_Y
    for (let row = 0; row < rows; row++) {
        rowY.push(y)
        y += NODE_HEIGHT + bandHeight(row)
    }
    const box = (key: string): Box => ({x: xOf(key), y: rowY[rowOf(key)] ?? PAD_Y, row: rowOf(key)})
    const bandTop = (row: number) => (rowY[row] ?? PAD_Y) + NODE_HEIGHT
    const mergeChannelY = (row: number, channel: number) => bandTop(row) + BAND_MARGIN + CHANNEL * channel + CHANNEL / 2
    // Child channels sit below the merge channels, bottom-aligned so the nearest child of every parent is the lowest.
    const childChannelY = (row: number, fromBottom: number) => bandTop(row) + BAND_MARGIN + CHANNEL * (mergeChannels[row] + childChannels[row] - 1 - fromBottom) + CHANNEL / 2

    // Nodes.
    const nodes: PlacedNode[] = []
    for (const branch of branches) {
        if (!slots.has(branch.id)) continue
        const at = box(branch.id)
        nodes.push({key: branch.id, x: at.x, y: at.y, branch, dim: only?.dim.has(branch.id)})
    }
    for (const [id, x] of upstreamX) nodes.push({key: `up:${id}`, x, y: PAD_Y, upstream: upstreams.get(id)![0]})

    // Arrows.
    const flow = (source: string, target: string) => graph.flows.find(f => f.sourceId === source && f.targetId === target)
    const project = (key: string, from: string, to: string, route: Point[], lane: 1 | -1): Arrow => {
        const f = flow(from, to)
        return arrow(key, from, to, route, lane, f?.state, f?.pending, byId.get(from)?.mergeTo === to)
    }

    const edges: Edge[] = []
    for (const [parentId, kids] of children) {
        const parent = box(parentId)
        const ports = portsFor(parent.x + NODE_WIDTH / 2, kids.length)
        const order = kids.map((kid, index) => ({kid, port: ports[index], dx: xOf(kid.id) + NODE_WIDTH / 2 - ports[index]}))
        const rankOf = (side: number) => order.filter(o => Math.sign(Math.round(o.dx)) === side).sort((a, b) => Math.abs(a.dx) - Math.abs(b.dx))
        const rank = new Map<string, number>()
        for (const side of [-1, 1]) rankOf(side).forEach((o, index) => rank.set(o.kid.id, index))
        for (const {kid, port, dx} of order) {
            const child = box(kid.id)
            const start = {x: port, y: parent.y + NODE_HEIGHT}
            const end = {x: child.x + NODE_WIDTH / 2, y: child.y}
            const route = Math.abs(dx) < 0.5 ? [start, end] : orthogonal(start, end, childChannelY(parent.row, rank.get(kid.id) ?? 0))
            const key = `p:${kid.id}`
            edges.push({
                key, kind: 'parent', from: parentId, to: kid.id,
                forward: project(`${key}:f`, parentId, kid.id, route, 1),
                back: project(`${key}:b`, kid.id, parentId, route, -1),
            })
        }
    }

    // Merge targets in neighbouring columns of one row (or one column): straight across, or down the shared gutter.
    for (const branch of branches) {
        if (!branch.mergeTo || branch.mergeTo === branch.parentId || !byId.has(branch.mergeTo) || byId.get(branch.mergeTo)?.parentId === branch.id) continue
        if (!slots.has(branch.id) || !slots.has(branch.mergeTo) || needsBand(branch.id, branch.mergeTo)) continue
        const route = directRoute(box(branch.id), box(branch.mergeTo))
        const key = `m:${branch.id}`
        edges.push({
            key, kind: 'mergeTo', from: branch.id, to: branch.mergeTo,
            forward: project(`${key}:f`, branch.id, branch.mergeTo, route, 1),
            back: project(`${key}:b`, branch.mergeTo, branch.id, route, -1),
        })
    }

    for (const plan of merges) {
        const route = bandRoute(box(plan.from), box(plan.to), mergeChannelY(plan.band, plan.channel))
        if (plan.kind === 'mergeTo') {
            edges.push({
                key: plan.key, kind: 'mergeTo', from: plan.from, to: plan.to,
                forward: project(`${plan.key}:f`, plan.from, plan.to, route, 1),
                back: project(`${plan.key}:b`, plan.to, plan.from, route, -1),
            })
        } else {
            const link = links.find(l => `u:${l.upstreamBranchId}:${l.branchId}` === plan.key)!
            edges.push(upstreamEdge(plan.key, plan.from, link, route))
        }
    }

    upstreamTop.sort((a, b) => xOf(a.branchId) - xOf(b.branchId)).forEach((link, index) => {
        const from = `up:${link.upstreamBranchId}`
        const source = box(from)
        const target = box(link.branchId)
        const start = {x: source.x + NODE_WIDTH / 2, y: source.y + NODE_HEIGHT}
        const end = {x: target.x + NODE_WIDTH / 2, y: target.y}
        const route = Math.abs(start.x - end.x) < 0.5 ? [start, end] : orthogonal(start, end, childChannelY(0, index % Math.max(1, childChannels[0])))
        edges.push(upstreamEdge(`u:${link.upstreamBranchId}:${link.branchId}`, from, link, route))
    })

    function upstreamEdge(key: string, from: string, link: UpstreamLink, route: Point[]): Edge {
        return {
            key, kind: 'upstream', from, to: link.branchId,
            forward: arrow(`${key}:f`, from, link.branchId, route, 1, link.pullState, link.behind, false),
            back: arrow(`${key}:b`, link.branchId, from, route, -1, link.pushState, undefined, false),
        }
    }

    const width = Math.max(...nodes.map(n => n.x + NODE_WIDTH), 0) + PAD_X
    // Same-row merges in the bottom row run in the band below it.
    const lowestChannel = Math.max(0, ...merges.map(m => mergeChannelY(m.band, m.channel) + LANE + BAND_MARGIN))
    const height = Math.max(Math.max(...nodes.map(n => n.y + NODE_HEIGHT), 0) + PAD_Y + 16, lowestChannel + PAD_Y)
    return {nodes, edges, width, height, shown: branches.length, total: graph.branches.length}
}

/** Where a parent's arrows leave its bottom edge: spread around its centre, one per child in order. */
function portsFor(center: number, count: number): number[] {
    const spacing = Math.min(PORT_SPACING, (NODE_WIDTH - 2 * 14) / Math.max(1, count))
    return Array.from({length: count}, (_, index) => center + (index - (count - 1) / 2) * spacing)
}

/** Down from `start`, across at `channel`, down into `end`. */
function orthogonal(start: Point, end: Point, channel: number): Point[] {
    return [start, {x: start.x, y: channel}, {x: end.x, y: channel}, end]
}

/** The side of `node` facing `other`; a node in the same column uses its right side. */
function sideToward(node: Box, other: Box): Side {
    return other.x < node.x - 0.5 ? 'left' : 'right'
}

function sidePoint(node: Box, side: Side): Point {
    return {x: side === 'left' ? node.x : node.x + NODE_WIDTH, y: node.y + NODE_HEIGHT / 2}
}

function gutterX(node: Box, side: Side): number {
    return side === 'left' ? node.x - GUTTER / 2 : node.x + NODE_WIDTH + GUTTER / 2
}

/** Neighbouring columns of one row: straight across. One column: out the right side, along the gutter, back in. */
function directRoute(from: Box, to: Box): Point[] {
    const fromSide = sideToward(from, to)
    if (from.row === to.row) return [sidePoint(from, fromSide), sidePoint(to, fromSide === 'left' ? 'right' : 'left')]
    const gutter = gutterX(from, 'right')
    const start = sidePoint(from, 'right')
    const end = sidePoint(to, 'right')
    return [start, {x: gutter, y: start.y}, {x: gutter, y: end.y}, end]
}

/** Out the source's side into its gutter, along a channel between the rows, then the target's gutter into its side. */
function bandRoute(from: Box, to: Box, channel: number): Point[] {
    const fromSide = sideToward(from, to)
    const toSide = sideToward(to, from)
    const start = sidePoint(from, fromSide)
    const end = sidePoint(to, toSide)
    const out = gutterX(from, fromSide)
    const into = gutterX(to, toSide)
    return [start, {x: out, y: start.y}, {x: out, y: channel}, {x: into, y: channel}, {x: into, y: end.y}, end]
}

function arrow(key: string, from: string, to: string, route: Point[], lane: 1 | -1, state: MergeState | undefined, pending: number | undefined, auto: boolean): Arrow {
    // Both arrows of a pair follow the same route, one on each side of it; the back one runs the other way.
    const shifted = offsetRoute(route, lane * LANE)
    const points = lane === 1 ? shifted : shifted.reverse()
    const {path, head} = drawArrow(points)
    return {key, from, to, path, head, label: labelPoint(points, lane), state: state ?? 'Unknown', pending, auto}
}

/** Removes repeated points and merges straight runs, so every remaining point is a turn. */
function simplify(points: Point[]): Point[] {
    const out: Point[] = []
    for (const p of points) {
        const last = out[out.length - 1]
        if (last && Math.abs(last.x - p.x) < 0.01 && Math.abs(last.y - p.y) < 0.01) continue
        if (out.length >= 2) {
            const a = out[out.length - 2]
            const b = out[out.length - 1]
            const straight = (Math.abs(a.x - b.x) < 0.01 && Math.abs(b.x - p.x) < 0.01) || (Math.abs(a.y - b.y) < 0.01 && Math.abs(b.y - p.y) < 0.01)
            if (straight) out.pop()
        }
        out.push(p)
    }
    return out
}

function direction(a: Point, b: Point): Point {
    const dx = b.x - a.x
    const dy = b.y - a.y
    const length = Math.hypot(dx, dy) || 1
    return {x: dx / length, y: dy / length}
}

/**
 * The route moved `offset` to its left (negative: right), segment by segment; turns are right angles, so each corner
 * moves by both neighbouring segments' normals.
 */
function offsetRoute(route: Point[], offset: number): Point[] {
    const points = simplify(route)
    if (points.length < 2) return points
    const normals = points.slice(1).map((p, index) => {
        const d = direction(points[index], p)
        return {x: -d.y, y: d.x}
    })
    return points.map((p, index) => {
        const before = normals[Math.max(0, index - 1)]
        const after = normals[Math.min(normals.length - 1, index)]
        if (index === 0) return {x: p.x + after.x * offset, y: p.y + after.y * offset}
        if (index === points.length - 1) return {x: p.x + before.x * offset, y: p.y + before.y * offset}
        return {x: p.x + (before.x + after.x) * offset, y: p.y + (before.y + after.y) * offset}
    })
}

/**
 * The path through `points` with rounded turns, stopping a head's length short of the last point, and the head itself
 * with its tip on the last point.
 */
function drawArrow(points: Point[]): {path: string; head: string} {
    const route = simplify(points)
    const tip = route[route.length - 1]
    const before = route[route.length - 2] ?? {x: tip.x, y: tip.y - 1}
    const d = direction(before, tip)
    const base = {x: tip.x - d.x * HEAD_LENGTH, y: tip.y - d.y * HEAD_LENGTH}
    const n = {x: -d.y, y: d.x}
    const head = `M ${f(tip.x)} ${f(tip.y)} L ${f(base.x + n.x * HEAD_HALF)} ${f(base.y + n.y * HEAD_HALF)} L ${f(base.x - n.x * HEAD_HALF)} ${f(base.y - n.y * HEAD_HALF)} Z`

    const line = [...route.slice(0, -1), base]
    let path = `M ${f(line[0].x)} ${f(line[0].y)}`
    for (let index = 1; index < line.length - 1; index++) {
        const corner = line[index]
        const a = line[index - 1]
        const b = line[index + 1]
        const r = Math.min(RADIUS, dist(a, corner) / 2, dist(corner, b) / 2)
        const d1 = direction(corner, a)
        const d2 = direction(corner, b)
        path += ` L ${f(corner.x + d1.x * r)} ${f(corner.y + d1.y * r)} Q ${f(corner.x)} ${f(corner.y)} ${f(corner.x + d2.x * r)} ${f(corner.y + d2.y * r)}`
    }
    const last = line[line.length - 1]
    path += ` L ${f(last.x)} ${f(last.y)}`
    return {path, head}
}

/**
 * The pill's place: on the arrow's longest straight run, the forward arrow a third of the way along and the back one
 * two thirds, so a pair's pills don't cover each other.
 */
function labelPoint(points: Point[], lane: 1 | -1): Point {
    const route = simplify(points)
    let best = 0
    let longest = -1
    for (let index = 0; index < route.length - 1; index++) {
        const length = dist(route[index], route[index + 1])
        if (length > longest) {
            longest = length
            best = index
        }
    }
    const a = route[best]
    const b = route[best + 1] ?? a
    const t = lane === 1 ? 0.38 : 0.62
    return {x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t}
}

function dist(a: Point, b: Point): number {
    return Math.hypot(b.x - a.x, b.y - a.y)
}

function f(value: number): string {
    return value.toFixed(1)
}
