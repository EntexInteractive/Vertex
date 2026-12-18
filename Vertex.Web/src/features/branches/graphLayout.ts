import type {HostSchemas} from '../../host/client'

export type BranchGraph = HostSchemas['BranchGraphDto']
export type BranchNode = HostSchemas['BranchNodeDto']
export type BranchFlow = HostSchemas['BranchFlowDto']
export type UpstreamLink = HostSchemas['UpstreamLinkDto']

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

/** A line between two placed nodes, with where its labels go. */
export type Edge = {
    key: string
    kind: 'parent' | 'mergeTo' | 'upstream'
    from: string
    to: string
    path: string
    /** Where the edge's pills go. */
    label: Point
    /** Parent → child, then child → parent; the merge target's for mergeTo. */
    down?: BranchFlow
    up?: BranchFlow
    auto?: boolean
}

export type Layout = {nodes: PlacedNode[]; edges: Edge[]; width: number; height: number}

/**
 * Lays the branches out as a tree from the top, like Perforce's stream graph: each branch below the one it was made
 * from, siblings left to right by age, parents centred over their children. Upstreams from other projects go in a
 * row above, over the branch they feed.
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
    const edges: Edge[] = []
    for (const branch of graph.branches) {
        const to = at.get(branch.id)
        if (!to) continue
        if (branch.parentId && at.has(branch.parentId)) {
            const from = at.get(branch.parentId)!
            const [path, label] = vertical(from, to)
            edges.push({
                key: `p:${branch.id}`, kind: 'parent', from: branch.parentId, to: branch.id, path, label,
                down: flow(branch.parentId, branch.id), up: flow(branch.id, branch.parentId), auto: branch.mergeTo === branch.parentId,
            })
        }
        if (branch.mergeTo && branch.mergeTo !== branch.parentId && at.has(branch.mergeTo)) {
            const target = at.get(branch.mergeTo)!
            const [path, label] = between(to, target)
            edges.push({key: `m:${branch.id}`, kind: 'mergeTo', from: branch.id, to: branch.mergeTo, path, label, up: flow(branch.id, branch.mergeTo), auto: true})
        }
    }
    for (const link of links) {
        const from = at.get(`up:${link.upstreamBranchId}`)
        const to = at.get(link.branchId)
        if (!from || !to) continue
        const [path, label] = vertical(from, to)
        edges.push({key: `u:${link.upstreamBranchId}:${link.branchId}`, kind: 'upstream', from: `up:${link.upstreamBranchId}`, to: link.branchId, path, label})
    }

    const width = Math.max(...nodes.map(n => n.x + NODE_WIDTH), 0) + PAD_X
    const height = Math.max(...nodes.map(n => n.y + NODE_HEIGHT), 0) + PAD_Y + 40
    return {nodes, edges, width, height}
}

/** From the bottom of one node to the top of a lower one. */
function vertical(from: Point, to: Point): [string, Point] {
    const x1 = from.x + NODE_WIDTH / 2
    const y1 = from.y + NODE_HEIGHT
    const x2 = to.x + NODE_WIDTH / 2
    const y2 = to.y
    const middle = (y1 + y2) / 2
    return [`M ${x1} ${y1} C ${x1} ${middle}, ${x2} ${middle}, ${x2} ${y2}`, {x: (x1 + x2) / 2, y: middle}]
}

/** A merge target that isn't the parent: under both nodes on one row, else from the facing sides. */
function between(from: Point, to: Point): [string, Point] {
    if (Math.abs(from.y - to.y) < 1) {
        const x1 = from.x + NODE_WIDTH / 2
        const x2 = to.x + NODE_WIDTH / 2
        const y = from.y + NODE_HEIGHT
        return [`M ${x1} ${y} C ${x1} ${y + 54}, ${x2} ${y + 54}, ${x2} ${y}`, {x: (x1 + x2) / 2, y: y + 40}]
    }
    const goingUp = to.y < from.y
    const x1 = from.x + NODE_WIDTH * 0.75
    const y1 = goingUp ? from.y : from.y + NODE_HEIGHT
    const x2 = to.x + NODE_WIDTH * 0.75
    const y2 = goingUp ? to.y + NODE_HEIGHT : to.y
    const middle = (y1 + y2) / 2
    return [`M ${x1} ${y1} C ${x1} ${middle}, ${x2} ${middle}, ${x2} ${y2}`, {x: (x1 + x2) / 2, y: middle}]
}
