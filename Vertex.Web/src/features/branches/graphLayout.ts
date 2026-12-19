import type {HostSchemas} from '../../host/client'

export type BranchGraph = HostSchemas['BranchGraphDto']
export type BranchNode = HostSchemas['BranchNodeDto']
export type BranchFlow = HostSchemas['BranchFlowDto']
export type UpstreamLink = HostSchemas['UpstreamLinkDto']
export type MergeState = HostSchemas['VMergeState']

export const NODE_WIDTH = 176
export const NODE_HEIGHT = 56
const COLUMN = 212
const ROW = 140
const PAD_X = 32
const PAD_Y = 28

export type Point = {x: number; y: number}

export type PlacedNode = {
    key: string
    x: number
    y: number
    branch?: BranchNode
    upstream?: UpstreamLink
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
    path: string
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

export type Layout = {nodes: PlacedNode[]; edges: Edge[]; width: number; height: number}

/**
 * Lays the branches out as a tree from the top, like Perforce's stream graph: each branch below the one it was made
 * from, siblings left to right by age, parents centred over their children. Upstreams from other projects go in a
 * row above, over the branch they feed. Every related pair gets two arrows, one each way.
 */
export function layoutGraph(graph: BranchGraph): Layout {
    const byId = new Map(graph.branches.map(b => [b.id, b]))
    const children = new Map<string, BranchNode[]>()
    const roots: BranchNode[] = []
    for (const branch of graph.branches) {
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
        const parent = byId.get(link.branchId)?.parentId
        return !parent || !graph.upstreams.some(other => other.branchId === parent && other.upstreamBranchId === link.upstreamBranchId)
    })
    const upstreamRow = links.length > 0 ? 1 : 0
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
        slots.set(branch.id, {slot, depth})
        return slot
    }
    const seen = new Set<string>()
    for (const root of roots) place(root, 0, seen)

    const position = (slot: number, row: number): Point => ({x: PAD_X + slot * COLUMN, y: PAD_Y + row * ROW})
    const nodes: PlacedNode[] = []
    const at = new Map<string, Point>()
    for (const branch of graph.branches) {
        const placed = slots.get(branch.id)
        if (!placed) continue
        const point = position(placed.slot, placed.depth + upstreamRow)
        at.set(branch.id, point)
        nodes.push({key: branch.id, ...point, branch})
    }

    // One node per upstream branch, over the first branch it feeds, never overlapping the one to its left.
    const upstreams = new Map<string, UpstreamLink[]>()
    for (const link of links) {
        const list = upstreams.get(link.upstreamBranchId) ?? []
        list.push(link)
        upstreams.set(link.upstreamBranchId, list)
    }
    const external = [...upstreams.entries()]
        .map(([id, links]) => ({id, links, x: Math.min(...links.map(l => at.get(l.branchId)?.x ?? PAD_X))}))
        .sort((a, b) => a.x - b.x)
    let lastX = -Infinity
    for (const item of external) {
        const x = Math.max(item.x, lastX + COLUMN)
        lastX = x
        const key = `up:${item.id}`
        at.set(key, {x, y: PAD_Y})
        nodes.push({key, x, y: PAD_Y, upstream: item.links[0]})
    }

    const flow = (source: string, target: string) => graph.flows.find(f => f.sourceId === source && f.targetId === target)
    const arrow = (key: string, from: string, to: string, [path, label]: [string, Point], state: MergeState | undefined, pending: number | undefined, auto: boolean): Arrow =>
        ({key, from, to, path, label, state: state ?? 'Unknown', pending, auto})
    const project = (key: string, from: string, to: string, lane: [string, Point]) => {
        const f = flow(from, to)
        return arrow(key, from, to, lane, f?.state, f?.pending, byId.get(from)?.mergeTo === to)
    }

    const edges: Edge[] = []
    for (const branch of graph.branches) {
        const to = at.get(branch.id)
        if (!to) continue
        if (branch.parentId && at.has(branch.parentId)) {
            const from = at.get(branch.parentId)!
            const key = `p:${branch.id}`
            edges.push({
                key, kind: 'parent', from: branch.parentId, to: branch.id,
                forward: project(`${key}:f`, branch.parentId, branch.id, vertical(from, to, -1)),
                back: project(`${key}:b`, branch.id, branch.parentId, vertical(from, to, 1, true)),
            })
        }
        if (branch.mergeTo && branch.mergeTo !== branch.parentId && at.has(branch.mergeTo) && byId.get(branch.mergeTo)?.parentId !== branch.id) {
            const target = at.get(branch.mergeTo)!
            const key = `m:${branch.id}`
            edges.push({
                key, kind: 'mergeTo', from: branch.id, to: branch.mergeTo,
                forward: project(`${key}:f`, branch.id, branch.mergeTo, between(to, target, -1)),
                back: project(`${key}:b`, branch.mergeTo, branch.id, between(to, target, 1, true)),
            })
        }
    }
    for (const link of links) {
        const node = `up:${link.upstreamBranchId}`
        const from = at.get(node)
        const to = at.get(link.branchId)
        if (!from || !to) continue
        const key = `u:${link.upstreamBranchId}:${link.branchId}`
        edges.push({
            key, kind: 'upstream', from: node, to: link.branchId,
            forward: arrow(`${key}:f`, node, link.branchId, vertical(from, to, -1), link.pullState, link.behind, false),
            back: arrow(`${key}:b`, link.branchId, node, vertical(from, to, 1, true), link.pushState, undefined, false),
        })
    }

    const width = Math.max(...nodes.map(n => n.x + NODE_WIDTH), 0) + PAD_X
    const height = Math.max(...nodes.map(n => n.y + NODE_HEIGHT), 0) + PAD_Y + 72
    return {nodes, edges, width, height}
}

/** How far apart the two arrows between a pair of nodes run. */
const LANE = 7
/** How far a pill sits beside its arrow's middle. */
const PILL_OFFSET = 22

/**
 * From the bottom of one node to the top of a lower one, in lane -1 (left) or 1 (right). `reverse` draws it from the
 * lower node up, so the arrowhead lands on the upper one.
 */
function vertical(from: Point, to: Point, lane: -1 | 1, reverse = false): [string, Point] {
    const x1 = from.x + NODE_WIDTH / 2 + lane * LANE
    const y1 = from.y + NODE_HEIGHT
    const x2 = to.x + NODE_WIDTH / 2 + lane * LANE
    const y2 = to.y
    const middle = (y1 + y2) / 2
    const path = reverse
        ? `M ${x2} ${y2} C ${x2} ${middle}, ${x1} ${middle}, ${x1} ${y1}`
        : `M ${x1} ${y1} C ${x1} ${middle}, ${x2} ${middle}, ${x2} ${y2}`
    return [path, {x: (x1 + x2) / 2 + lane * PILL_OFFSET, y: middle}]
}

/**
 * A merge target that isn't the parent, in lane -1 or 1: under both nodes when they share a row (the two arrows nested,
 * one deeper than the other), else from the facing sides. `reverse` draws it from `to` back to `from`.
 */
function between(from: Point, to: Point, lane: -1 | 1, reverse = false): [string, Point] {
    if (Math.abs(from.y - to.y) < 1) {
        const side = Math.sign(to.x - from.x) || 1
        const depth = lane < 0 ? 62 : 44
        const x1 = from.x + NODE_WIDTH / 2 + (lane < 0 ? -side : side) * LANE
        const x2 = to.x + NODE_WIDTH / 2 + (lane < 0 ? side : -side) * LANE
        const y = from.y + NODE_HEIGHT
        const [a, b] = reverse ? [x2, x1] : [x1, x2]
        return [`M ${a} ${y} C ${a} ${y + depth}, ${b} ${y + depth}, ${b} ${y}`, {x: (x1 + x2) / 2 + lane * PILL_OFFSET, y: y + depth * 0.75}]
    }
    const goingUp = to.y < from.y
    const x1 = from.x + NODE_WIDTH * 0.75 + lane * LANE
    const y1 = goingUp ? from.y : from.y + NODE_HEIGHT
    const x2 = to.x + NODE_WIDTH * 0.75 + lane * LANE
    const y2 = goingUp ? to.y + NODE_HEIGHT : to.y
    const middle = (y1 + y2) / 2
    const path = reverse
        ? `M ${x2} ${y2} C ${x2} ${middle}, ${x1} ${middle}, ${x1} ${y1}`
        : `M ${x1} ${y1} C ${x1} ${middle}, ${x2} ${middle}, ${x2} ${y2}`
    return [path, {x: (x1 + x2) / 2 + lane * PILL_OFFSET, y: middle}]
}
