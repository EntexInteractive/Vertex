import {type FormEvent, useEffect, useRef, useState} from 'react'
import {Navigate, useSearchParams} from 'react-router'
import {canManageUsers, useSession} from '../../app/session'
import {useShownBranch} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, ContextMenu, type MenuItem, Modal, PaneHeader, RefreshButton} from '../../components/ui'
import {useMenuAt} from '../../components/useMenuAt'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useEventStream, useHostQuery} from '../../host/useHost'
import {formatBytes, plural} from '../../lib/format'
import {When} from '../users/AccountsTab'
import {errorText} from '../users/errorText'

type Agent = HostSchemas['VAgent']
type Job = HostSchemas['VJob']
type NewToken = HostSchemas['AgentTokenDto']
type Pending = {title: string; body: string; confirm: string; danger?: boolean; run: () => Promise<unknown>; done: string}
type Notice = {tone: 'success' | 'error' | 'warning' | 'info'; text: string}

const ROW_HEIGHT = 48

/** Events tend to come in bursts (a pool of agents reconnecting after a server restart): one reload covers a burst. */
const RELOAD_DELAY_MS = 250

/**
 * The Agents section, like `vx agent`: machines running VertexAgent that take jobs from the server, shared by every
 * project. Add one (the page shows the line to run on that machine), see which are connected, what they're doing and
 * how much disk they have left, change their pools, turn them off and on, give one a new token, remove one, or send a test job through the whole
 * path. Server admins only; the server checks too.
 */
export function AgentsPage() {
    const {permissions, permissionsCurrent, session, project} = useSession()
    const branch = useShownBranch()
    const [params, setParams] = useSearchParams()
    const [reload, setReload] = useState(0)
    const [notice, setNotice] = useState<Notice>()
    const [secret, setSecret] = useState<NewToken>()
    const [open, setOpen] = useState<string>()
    const [poolsFor, setPoolsFor] = useState<Agent>()
    const [pending, setPending] = useState<Pending>()
    const [busy, setBusy] = useState(false)
    const [testing, setTesting] = useState<string | null>()
    const [pool, setPool] = useState('')

    const admin = canManageUsers(permissions)
    const agents = useHostQuery(signal => admin ? call(host.GET('/api/agents', {signal})) : Promise.resolve([] as Agent[]), [reload, admin])
    const shown = agents.data?.find(a => a.name === open)
    const connected = (agents.data ?? []).filter(a => a.online).length
    const pools = poolsOf(agents.data ?? [])
    // A pool that emptied (its last agent was removed) falls back to every agent.
    const shownPool = pools.some(p => p.key === pool) ? pool : ''
    const listed = (agents.data ?? []).filter(a => shownPool === '' || a.pools.includes(shownPool))

    // Follow the server's agent events (agent.connected, agent.busy, ...) and reload on each burst. 'resync' comes
    // whenever the stream (re)connects, which covers anything missed while it was down.
    const reloadTimer = useRef<number>(undefined)
    useEffect(() => () => window.clearTimeout(reloadTimer.current), [])
    useEventStream(admin ? '/api/agents/events' : null, event => {
        if (event.type !== 'resync' && !event.type.startsWith('agent.')) return
        window.clearTimeout(reloadTimer.current)
        reloadTimer.current = window.setTimeout(() => setReload(n => n + 1), RELOAD_DELAY_MS)
    })

    // Adding makes the token at once and shows the line to run: the agent names itself and joins its pools when it connects.
    const [adding, setAdding] = useState(false)
    const addAgent = async () => {
        setAdding(true)
        setNotice(undefined)
        try {
            setSecret(await call(host.POST('/api/agents')))
            setReload(n => n + 1)
        } catch (e) {
            setNotice({tone: 'error', text: errorText(e)})
        } finally {
            setAdding(false)
        }
    }

    // The command palette's "Add a build agent" opens the page with ?add=1.
    const addRequested = params.get('add') === '1'
    useEffect(() => {
        if (!addRequested || !admin) return
        setParams({}, {replace: true})
        // Started from a callback, as a click would: the request's state changes happen outside the effect.
        void Promise.resolve().then(addAgent)
        // Runs once per request in the address.
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [addRequested, admin])

    if (!permissions || !permissionsCurrent) return null
    if (!admin) return <Navigate to="/" replace/>

    const run = async (change: Pending) => {
        setBusy(true)
        try {
            await change.run()
            setNotice({tone: 'success', text: change.done})
            setReload(n => n + 1)
        } catch (e) {
            setNotice({tone: 'error', text: errorText(e)})
        } finally {
            setBusy(false)
            setPending(undefined)
        }
    }

    const sendTest = async (agent: string | null) => {
        if (!project) {
            setNotice({tone: 'error', text: 'Pick a project in the top bar first: the test job is recorded in its history of events.'})
            return
        }
        setTesting(agent)
        setNotice(undefined)
        const start = Date.now()
        try {
            const job = await call(host.POST('/api/agents/test', {body: {projectId: project.id, branchId: branch?.id ?? null, agent}}))
            setNotice(describeTest(job, (Date.now() - start) / 1000))
        } catch (e) {
            setNotice({tone: 'error', text: errorText(e)})
        } finally {
            setTesting(undefined)
            setReload(n => n + 1)
        }
    }

    const ask = {
        disable: (agent: Agent) => setPending(agent.enabled
            ? {
                title: `Disable ${agent.name}`, confirm: 'Disable', danger: true, done: `Disabled ${agent.name}: it gets no new jobs.`,
                body: `${agent.name} stays connected but gets no new jobs${agent.currentJob ? `, and finishes job #${agent.currentJob.number} first` : ''}. Enable it again any time.`,
                run: () => call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: false, pools: null}})),
            }
            : {
                title: `Enable ${agent.name}`, confirm: 'Enable', done: `Enabled ${agent.name}: it takes jobs again.`, body: `${agent.name} takes jobs again${agent.online ? '' : ' once it connects'}.`,
                run: () => call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: true, pools: null}})),
            }),
        token: (agent: Agent) => setPending({
            title: `New token for ${agent.name}`, confirm: 'Make new token', danger: true, done: `Made a new token for ${agent.name}.`,
            body: `${agent.name}'s current token stops working at once, and a running agent disconnects. Start it again with the line shown next.`,
            run: async () => setSecret(await call(host.POST('/api/agents/{name}/token', {params: {path: {name: agent.name}}}))),
        }),
        remove: (agent: Agent) => setPending({
            title: `Remove ${agent.name}`, confirm: 'Remove', danger: true, done: `Removed ${agent.name}.`,
            body: `Its token stops working and it disconnects${agent.currentJob ? `; job #${agent.currentJob.number} goes back in the queue` : ''}. To use the machine again, add it again.`,
            run: () => call(host.DELETE('/api/agents/{name}', {params: {path: {name: agent.name}}})),
        }),
    }

    return (
        <div className="agents-page">
            <PaneHeader title="Agents" count={agents.data?.length}>
                {pools.length > 0 && (
                    <select className="grant-level agents-pool" value={shownPool} onChange={e => setPool(e.target.value)} aria-label="Pool"
                            title="Show the agents in one pool. Every agent starts in its OS's and CPU type's pools; jobs ask for pools.">
                        <option value="">All agents ({connected} of {agents.data?.length ?? 0} online)</option>
                        {pools.map(p => <option key={p.key} value={p.key}>{p.key} ({p.online} of {p.total} online)</option>)}
                    </select>
                )}
                <RefreshButton loading={agents.loading} onClick={() => setReload(n => n + 1)}/>
                <button type="button" className="button small" onClick={() => void sendTest(null)} disabled={testing !== undefined || connected === 0 || !project}
                        title={!project ? 'Pick a project first' : connected === 0 ? 'No agent is connected' : 'Send a test job to any connected agent, like vx agent test'}>
                    <Icon name="check" size={13}/>
                    {testing === null ? 'Testing…' : 'Send test job'}
                </button>
                <button type="button" className={adding ? 'button small primary busy' : 'button small primary'} onClick={() => void addAgent()} disabled={adding}
                        title="Make a token for a new agent and show the line to run on its machine">
                    <Icon name={adding ? 'refresh' : 'plus'} size={13}/>
                    Add agent
                </button>
            </PaneHeader>
            {agents.error && <Banner tone="error">{agents.error.message}</Banner>}
            {testing !== undefined && <Banner tone="info" icon="clock">Waiting for {testing ?? 'an agent'} to take the test job…</Banner>}
            {notice && <Banner tone={notice.tone} onDismiss={() => setNotice(undefined)}>{notice.text}</Banner>}
            <p className="users-hint muted">
                Machines running VertexAgent that take jobs from this server, shared by every project. {agents.data?.length ? `${connected} of ${agents.data.length} connected.` : ''}
            </p>
            <div className="users-columns agents" aria-hidden="true">
                <span/>
                <span>Agent</span>
                <span>Status</span>
                <span>Pools</span>
                <span>Free disk</span>
                <span>Version</span>
                <span>Last seen</span>
                <span/>
            </div>
            <div className="changes-list">
                {agents.loading && !agents.data ? (
                    <EmptyState icon="clock" title="Loading agents…"/>
                ) : (agents.data ?? []).length === 0 ? (
                    <EmptyState icon="server" title="No build agents yet">
                        Add one, then run the line it gives you on the build machine. It connects to this server and waits for jobs.
                    </EmptyState>
                ) : listed.length === 0 ? (
                    <EmptyState icon="server" title="No agents in this pool"/>
                ) : (
                    <VirtualList items={listed} rowHeight={ROW_HEIGHT} label="Agents" render={item => (
                        <AgentRow agent={item} busy={busy || testing !== undefined} onOpen={() => setOpen(item.name)} onPools={() => setPoolsFor(item)}
                                  onTest={() => void sendTest(item.name)} onDisable={() => ask.disable(item)} onToken={() => ask.token(item)} onRemove={() => ask.remove(item)}/>
                    )}/>
                )}
            </div>
            {poolsFor && (
                <PoolsDialog agent={poolsFor} onClose={() => setPoolsFor(undefined)} onSaved={agent => {
                    setPoolsFor(undefined)
                    setNotice({tone: 'success', text: agent.pools.length ? `${agent.name} is in ${agent.pools.join(', ')}.` : `${agent.name} is in no pools: only jobs aimed at it by name run there.`})
                    setReload(n => n + 1)
                }}/>
            )}
            {secret && <EnrollDialog token={secret} server={session?.server ?? ''} onClose={() => setSecret(undefined)}/>}
            {shown && !pending && !poolsFor && !secret && (
                <AgentDialog agent={shown} onClose={() => setOpen(undefined)} onPools={() => setPoolsFor(shown)}/>
            )}
            {pending && (
                <ConfirmDialog title={pending.title} confirm={pending.confirm} danger={pending.danger} busy={busy} onConfirm={() => void run(pending)} onClose={() => setPending(undefined)}>
                    {pending.body}
                </ConfirmDialog>
            )}
        </div>
    )
}

function describeTest(job: Job, seconds: number): Notice {
    const agent = job.agent ?? 'An agent'
    switch (job.status) {
        case 'succeeded':
            return {tone: 'success', text: `${agent} took test job #${job.number} and finished it in ${seconds.toFixed(1)} s.`}
        case 'failed':
            return {tone: 'error', text: `${agent} failed test job #${job.number}: ${job.message ?? 'no reason given'}`}
        case 'queued':
            return {tone: 'warning', text: `No agent took test job #${job.number} within ${Math.round(seconds)} s; it's still queued. A busy or disabled agent doesn't take it.`}
        default:
            return {tone: 'warning', text: `${agent} has test job #${job.number} but didn't report it finished within ${Math.round(seconds)} s. Check that agent's log.`}
    }
}

const STATUS_TEXT: Record<Agent['status'], string> = {Online: 'Online', Busy: 'Busy', Offline: 'Offline', Disabled: 'Disabled'}

function StatusBadge({agent}: {agent: Agent}) {
    return (
        <span className={`agent-status ${agent.status.toLowerCase()}`} title={agent.status === 'Disabled' && agent.online ? 'Connected, but takes no jobs' : undefined}>
            <i aria-hidden="true"/>
            {STATUS_TEXT[agent.status]}
        </span>
    )
}

type Pool = {key: string; online: number; total: number}

const OS_NAMES: Record<string, string> = {windows: 'Windows', linux: 'Linux', macos: 'macOS'}

function osName(os: string): string {
    return OS_NAMES[os] ?? os.charAt(0).toUpperCase() + os.slice(1)
}

/** Every pool the agents are in, with how many of each are online: the biggest first. */
function poolsOf(agents: Agent[]): Pool[] {
    const pools = new Map<string, Pool>()
    for (const agent of agents) {
        for (const key of agent.pools) {
            const pool = pools.get(key) ?? {key, online: 0, total: 0}
            pool.total++
            if (agent.online) pool.online++
            pools.set(key, pool)
        }
    }
    return [...pools.values()].sort((a, b) => b.total - a.total || a.key.localeCompare(b.key))
}

/** The OS and CPU type as bubbles next to the machine's name. */
function SystemChips({agent}: {agent: Agent}) {
    if (!agent.os) return null
    return (
        <>
            <span className="agent-chip os">{osName(agent.os)}</span>
            {agent.arch && <span className="agent-chip">{agent.arch}</span>}
        </>
    )
}

/** The pools jobs can ask for. */
function Pools({agent}: {agent: Agent}) {
    if (agent.pools.length === 0) return <span className="muted">{agent.host ? 'None' : 'Joins its pools when it connects'}</span>
    return (
        <span className="agent-pools">
            {agent.pools.map(p => <span key={p} className="agent-pool">{p}</span>)}
        </span>
    )
}

/** Running out: under a tenth of the drive, or under 20 GB. Builds fail in odd ways when the disk fills. */
const LOW_DISK_BYTES = 20 * 1024 ** 3

function diskLow(agent: Agent): boolean {
    const free = agent.diskFreeBytes ?? 0
    return agent.diskTotalBytes != null && agent.diskTotalBytes > 0 && (free < agent.diskTotalBytes / 10 || free < LOW_DISK_BYTES)
}

/** Free space on the agent's drive, as a bar of what's used and the free amount. */
function Disk({agent, wide}: {agent: Agent; wide?: boolean}) {
    const total = agent.diskTotalBytes
    const free = agent.diskFreeBytes
    if (total == null || total <= 0 || free == null) return <span className="muted">{wide ? 'Unknown: the agent hasn\'t reported it yet' : ''}</span>
    const used = Math.min(100, Math.max(0, (1 - free / total) * 100))
    const low = diskLow(agent)
    return (
        <span className={`agent-disk ${low ? 'low' : ''} ${wide ? 'wide' : ''}`} title={`${formatBytes(free)} free of ${formatBytes(total)}${agent.root ? ` on the drive holding ${agent.root}` : ''}`}>
            <span className="agent-disk-bar" aria-hidden="true"><i style={{width: `${used}%`}}/></span>
            <span>{wide ? `${formatBytes(free)} free of ${formatBytes(total)}` : formatBytes(free)}</span>
        </span>
    )
}

function AgentRow({agent, busy, onOpen, onPools, onTest, onDisable, onToken, onRemove}: {
    agent: Agent
    busy: boolean
    onOpen: () => void
    onPools: () => void
    onTest: () => void
    onDisable: () => void
    onToken: () => void
    onRemove: () => void
}) {
    const menu = useMenuAt()
    const connected = agent.online
    const items: MenuItem[] = [
        {label: 'Details', icon: 'eye', onClick: onOpen},
        {label: 'Edit pools…', icon: 'tasks', onClick: onPools, disabled: busy},
        {label: 'Send test job', icon: 'check', onClick: onTest, disabled: busy || agent.status !== 'Online'},
        'separator',
        {label: agent.enabled ? 'Disable…' : 'Enable…', icon: agent.enabled ? 'lock' : 'unlock', danger: agent.enabled, onClick: onDisable, disabled: busy},
        {label: 'New token…', icon: 'key', onClick: onToken, disabled: busy},
        {label: 'Remove…', icon: 'trash', danger: true, onClick: onRemove, disabled: busy},
    ]
    return (
        <div className={`users-row agents clickable ${agent.enabled ? '' : 'disabled'}`} role="row" onClick={onOpen} title={`Show ${agent.name}`}>
            <span className={`group-badge agent ${connected ? 'connected' : ''}`}><Icon name="server" size={14}/></span>
            <span className="users-name">
                <b>
                    <span className="agent-host">{agent.host ?? agent.name}</span>
                </b>
                <small>{subtitle(agent)}</small>
            </span>
            <StatusBadge agent={agent}/>
            <Pools agent={agent}/>
            <Disk agent={agent}/>
            <span className="muted">{agent.version ?? ''}</span>
            {connected ? <time>Now</time> : <When at={agent.lastSeenAt}/>}
            <button type="button" className="icon-button row-menu" aria-label={`Actions for ${agent.name}`} title="Actions" aria-expanded={menu.at !== undefined}
                    onClick={event => {
                        event.stopPropagation()
                        if (menu.at) menu.close()
                        else menu.open(event)
                    }}>
                <Icon name="more" size={15}/>
            </button>
            {menu.at && (
                <div onClick={event => event.stopPropagation()}>
                    <ContextMenu x={menu.at.x} y={menu.at.y} items={items} onClose={menu.close}/>
                </div>
            )}
        </div>
    )
}

/** Under the machine's name: the agent's own name when it differs, its address, and the job it's on. */
function subtitle(agent: Agent): string {
    if (!agent.host) return 'Waiting for its machine to connect'
    const parts = [agent.host.toLowerCase() !== agent.name.toLowerCase() ? agent.name : null,
        agent.addresses[0] ?? agent.remoteAddress,
        agent.currentJob ? `Job #${agent.currentJob.number}: ${agent.currentJob.kind} in ${agent.currentJob.project}` : null]
    return parts.filter(Boolean).join(' · ')
}

/** Splits "ue5, gpu windows" into pools. */
function parsePools(text: string): string[] {
    return text.split(/[\s,]+/).map(l => l.trim().toLowerCase()).filter(l => l.length > 0)
}

/** The line that enrolls the agent, with its token, shown only this once. */
function EnrollDialog({token, server, onClose}: {token: NewToken; server: string; onClose: () => void}) {
    const [copied, setCopied] = useState(false)
    const command = `VertexAgent --server ${server.replace(/\/+$/, '')} --token ${token.token}`
    // A new agent has never connected: it doesn't have its machine's name yet.
    const isNew = !token.agent.host
    return (
        <Modal title={isNew ? 'Add a build agent' : `Start ${token.agent.name}`} onClose={onClose} footer={<button type="button" className="button primary" onClick={onClose}>Done</button>}>
            <div className="form">
                <p>On the build machine, run this once. It saves the server and token, so later starts, and the service, need no arguments:</p>
                <div className="secret-box">
                    <code>{command}</code>
                    <button type="button" className="button small" onClick={() => {
                        void navigator.clipboard.writeText(command).then(() => setCopied(true))
                    }}>
                        <Icon name={copied ? 'check' : 'copy'} size={13}/>
                        {copied ? 'Copied' : 'Copy'}
                    </button>
                </div>
                {isNew && <p>The agent names itself after the machine and joins its OS's and CPU type's pools (like <code>windows</code> and <code>x64</code>). Add it to more pools once it shows up here.</p>}
                <Banner tone="warning">Copy it now: the token won't be shown again. Anyone with it can take jobs as {isNew ? 'this agent' : token.agent.name}.</Banner>
                <p className="muted users-note">
                    If the machine reaches the server by another address, use that instead. The token doesn't expire{isNew ? '.' : <>; make a new one here or with <code>vx agent token {token.agent.name}</code>.</>}
                </p>
            </div>
        </Modal>
    )
}

/** `vx agent pool`: the agent's pools, as one editable list. */
function PoolsDialog({agent, onClose, onSaved}: {agent: Agent; onClose: () => void; onSaved: (agent: Agent) => void}) {
    const [pools, setPools] = useState(agent.pools.join(', '))
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (busy) return
        setBusy(true)
        setError(undefined)
        try {
            onSaved(await call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: null, pools: parsePools(pools)}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title={`${agent.name}: pools`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="agent-pools-form" className="button primary" disabled={busy}>Save pools</button>
            </>
        }>
            <form id="agent-pools-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Pools</span>
                    <input value={pools} onChange={e => setPools(e.target.value)} autoFocus spellCheck={false} autoComplete="off" placeholder="e.g. windows, x64, ue5"/>
                    <small>Separate them with commas or spaces. A job runs only on an agent in every pool it asks for.</small>
                </label>
                <p className="muted users-note">
                    {agent.os
                        ? <>It started in <code>{agent.os}</code>{agent.arch ? <> and <code>{agent.arch}</code></> : null}, its OS and CPU type. Take it out of those only if jobs for them shouldn't run here.</>
                        : 'It joins its OS\'s and CPU type\'s pools when it first connects.'}
                </p>
            </form>
        </Modal>
    )
}

/** One agent: its machine, pools and what it's doing. */
function AgentDialog({agent, onClose, onPools}: {agent: Agent; onClose: () => void; onPools: () => void}) {
    const job = agent.currentJob
    // The server sees the router's or proxy's address when the agent is behind one: show it only when it adds something.
    const seenAs = agent.remoteAddress && !agent.addresses.includes(agent.remoteAddress) ? agent.remoteAddress : null
    return (
        <Modal title={agent.name} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onPools}>
                    <Icon name="tasks" size={14}/>
                    Edit pools
                </button>
                <button type="button" className="button primary" onClick={onClose}>Close</button>
            </>
        }>
            <dl className="agent-facts">
                <dt>Status</dt>
                <dd><StatusBadge agent={agent}/></dd>
                <dt>Job</dt>
                <dd>{job ? `#${job.number} ${job.kind} in ${job.project}/${job.branch}, requested by ${job.requestedBy} (${job.status})` : <span className="muted">None</span>}</dd>
                <dt>Pools</dt>
                <dd><Pools agent={agent}/></dd>
                <dt>Machine</dt>
                <dd>{agent.host ? <span className="agent-machine">{agent.host} <SystemChips agent={agent}/></span> : <span className="muted">Waiting for its machine to connect</span>}</dd>
                {agent.osVersion && <><dt>OS</dt><dd>{agent.osVersion}</dd></>}
                {agent.addresses.length > 0 || seenAs ? (
                    <>
                        <dt>IP address</dt>
                        <dd className="agent-addresses">
                            {agent.addresses.map(a => <code key={a}>{a}</code>)}
                            {seenAs && <span className="muted">{agent.addresses.length ? `Connects through ${seenAs}` : <code>{seenAs}</code>}</span>}
                        </dd>
                    </>
                ) : null}
                {agent.cpu || agent.cores ? <><dt>CPU</dt><dd>{[agent.cpu, agent.cores ? plural(agent.cores, 'core') : null].filter(Boolean).join(', ')}</dd></> : null}
                {agent.memoryBytes ? <><dt>Memory</dt><dd>{formatBytes(agent.memoryBytes)}</dd></> : null}
                <dt>Disk</dt>
                <dd>
                    <Disk agent={agent} wide/>
                    {agent.diskCheckedAt && <small className="muted agent-fact-note">As of <When at={agent.diskCheckedAt}/>; it's checked when the agent connects and after each job.</small>}
                </dd>
                {agent.root && <><dt>Folder</dt><dd><code className="agent-path">{agent.root}</code></dd></>}
                <dt>Version</dt>
                <dd>{agent.version ?? <span className="muted">Unknown</span>}</dd>
                <dt>Connected</dt>
                <dd>{agent.online ? <When at={agent.connectedAt}/> : <>No; last seen <When at={agent.lastSeenAt}/></>}</dd>
                <dt>Added</dt>
                <dd><When at={agent.createdAt}/></dd>
            </dl>
        </Modal>
    )
}
