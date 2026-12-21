import {type FormEvent, useEffect, useRef, useState} from 'react'
import {Navigate, useSearchParams} from 'react-router'
import {canManageUsers, useSession} from '../../app/session'
import {useShownBranch} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, ContextMenu, type MenuItem, Modal, PaneHeader} from '../../components/ui'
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
 * project. Add one (the page shows the line to run on that machine), see which are connected and what they're doing,
 * change their labels, turn them off and on, give one a new token, remove one, or send a test job through the whole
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
    const [labelsFor, setLabelsFor] = useState<Agent>()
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
    const listed = (agents.data ?? []).filter(a => shownPool === '' || poolKey(a) === shownPool)

    // Follow the server's agent events (agent.connected, agent.busy, ...) and reload on each burst. 'resync' comes
    // whenever the stream (re)connects, which covers anything missed while it was down.
    const reloadTimer = useRef<number>(undefined)
    useEffect(() => () => window.clearTimeout(reloadTimer.current), [])
    useEventStream(admin ? '/api/agents/events' : null, event => {
        if (event.type !== 'resync' && !event.type.startsWith('agent.')) return
        window.clearTimeout(reloadTimer.current)
        reloadTimer.current = window.setTimeout(() => setReload(n => n + 1), RELOAD_DELAY_MS)
    })

    // The Add dialog lives in the address (?add=1), so the command palette can open it.
    const adding = params.get('add') === '1'
    const setAdding = (open: boolean) => setParams(open ? {add: '1'} : {}, {replace: !open})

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
                run: () => call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: false, labels: null}})),
            }
            : {
                title: `Enable ${agent.name}`, confirm: 'Enable', done: `Enabled ${agent.name}: it takes jobs again.`, body: `${agent.name} takes jobs again${agent.online ? '' : ' once it connects'}.`,
                run: () => call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: true, labels: null}})),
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
                            title="Agents by the system they run on: the OS and CPU type each one reports">
                        <option value="">All pools ({connected} of {agents.data?.length ?? 0} online)</option>
                        {pools.map(p => <option key={p.key} value={p.key}>{p.name} ({p.online} of {p.total} online)</option>)}
                    </select>
                )}
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
                <button type="button" className="button small" onClick={() => void sendTest(null)} disabled={testing !== undefined || connected === 0 || !project}
                        title={!project ? 'Pick a project first' : connected === 0 ? 'No agent is connected' : 'Send a test job to any connected agent, like vx agent test'}>
                    <Icon name="check" size={13}/>
                    {testing === null ? 'Testing…' : 'Send test job'}
                </button>
                <button type="button" className="button small primary" onClick={() => setAdding(true)}>
                    <Icon name="plus" size={13}/>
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
                <span>Labels</span>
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
                        <AgentRow agent={item} busy={busy || testing !== undefined} onOpen={() => setOpen(item.name)} onLabels={() => setLabelsFor(item)}
                                  onTest={() => void sendTest(item.name)} onDisable={() => ask.disable(item)} onToken={() => ask.token(item)} onRemove={() => ask.remove(item)}/>
                    )}/>
                )}
            </div>
            {adding && (
                <AddAgentDialog onClose={() => setAdding(false)} onAdded={token => {
                    setAdding(false)
                    setSecret(token)
                    setReload(n => n + 1)
                }}/>
            )}
            {labelsFor && (
                <LabelsDialog agent={labelsFor} onClose={() => setLabelsFor(undefined)} onSaved={agent => {
                    setLabelsFor(undefined)
                    setNotice({tone: 'success', text: `${agent.name}'s labels: ${agent.labels.length ? agent.labels.join(', ') : 'none'}.`})
                    setReload(n => n + 1)
                }}/>
            )}
            {secret && <EnrollDialog token={secret} server={session?.server ?? ''} onClose={() => setSecret(undefined)}/>}
            {shown && !pending && !labelsFor && !secret && (
                <AgentDialog agent={shown} onClose={() => setOpen(undefined)} onLabels={() => setLabelsFor(shown)}/>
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

type Pool = {key: string; name: string; online: number; total: number}

const OS_NAMES: Record<string, string> = {windows: 'Windows', linux: 'Linux', macos: 'macOS'}

function osName(os: string): string {
    return OS_NAMES[os] ?? os.charAt(0).toUpperCase() + os.slice(1)
}

/** The system an agent runs on, e.g. `windows/x64`; agents that never connected haven't said. */
function poolKey(agent: Agent): string {
    return agent.os ? `${agent.os}/${agent.arch ?? ''}` : 'none'
}

/** One pool per OS and CPU type among the agents, e.g. Windows x64 and Linux arm64, most agents first. */
function poolsOf(agents: Agent[]): Pool[] {
    const pools = new Map<string, Pool>()
    for (const agent of agents) {
        const key = poolKey(agent)
        const name = agent.os ? `${osName(agent.os)} ${agent.arch ?? ''}`.trim() : 'Never connected'
        const pool = pools.get(key) ?? {key, name, online: 0, total: 0}
        pool.total++
        if (agent.online) pool.online++
        pools.set(key, pool)
    }
    return [...pools.values()].sort((a, b) => b.total - a.total || a.name.localeCompare(b.name))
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

/** Labels jobs can match: the admin's in full, the agent's own dimmed. OS and CPU type show as bubbles instead. */
function Labels({agent}: {agent: Agent}) {
    const own = agent.reportedLabels.filter(l => !agent.labels.includes(l) && l !== agent.os && l !== agent.arch)
    if (agent.labels.length === 0 && own.length === 0) return <span className="muted">None</span>
    return (
        <span className="agent-labels">
            {agent.labels.map(l => <span key={l} className="agent-label">{l}</span>)}
            {own.map(l => <span key={l} className="agent-label reported" title="Reported by the agent">{l}</span>)}
        </span>
    )
}

function AgentRow({agent, busy, onOpen, onLabels, onTest, onDisable, onToken, onRemove}: {
    agent: Agent
    busy: boolean
    onOpen: () => void
    onLabels: () => void
    onTest: () => void
    onDisable: () => void
    onToken: () => void
    onRemove: () => void
}) {
    const menu = useMenuAt()
    const connected = agent.online
    const items: MenuItem[] = [
        {label: 'Details', icon: 'eye', onClick: onOpen},
        {label: 'Edit labels…', icon: 'tasks', onClick: onLabels, disabled: busy},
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
                    <SystemChips agent={agent}/>
                </b>
                <small>{subtitle(agent)}</small>
            </span>
            <StatusBadge agent={agent}/>
            <Labels agent={agent}/>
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

/** Under the machine's name: the agent's own name when it differs, and the job it's on. */
function subtitle(agent: Agent): string {
    if (!agent.host) return 'Never connected'
    const parts = [agent.host.toLowerCase() !== agent.name.toLowerCase() ? agent.name : null,
        agent.currentJob ? `Job #${agent.currentJob.number}: ${agent.currentJob.kind} in ${agent.currentJob.project}` : null]
    return parts.filter(Boolean).join(' · ')
}

/** Splits "ue5, gpu windows" into labels. */
function parseLabels(text: string): string[] {
    return text.split(/[\s,]+/).map(l => l.trim().toLowerCase()).filter(l => l.length > 0)
}

/** `vx agent add`: a name and labels; next comes the line to run on the machine. */
function AddAgentDialog({onClose, onAdded}: {onClose: () => void; onAdded: (token: NewToken) => void}) {
    const [name, setName] = useState('')
    const [labels, setLabels] = useState('')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!name.trim() || busy) return
        setBusy(true)
        setError(undefined)
        try {
            onAdded(await call(host.POST('/api/agents', {body: {name: name.trim(), labels: parseLabels(labels)}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title="Add a build agent" onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="add-agent-form" className="button primary" disabled={!name.trim() || busy}>
                    <Icon name="server" size={14}/>
                    Add agent
                </button>
            </>
        }>
            <form id="add-agent-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Name</span>
                    <input value={name} onChange={e => setName(e.target.value)} autoFocus spellCheck={false} autoComplete="off" maxLength={64} placeholder="e.g. build-01"/>
                    <small>One per machine. Letters, digits, '.', '-' and '_'.</small>
                </label>
                <label className="field">
                    <span>Labels <span className="muted">(optional)</span></span>
                    <input value={labels} onChange={e => setLabels(e.target.value)} spellCheck={false} autoComplete="off" placeholder="e.g. ue5, gpu"/>
                    <small>What jobs can ask this machine for. Its OS and CPU type are added by the agent itself.</small>
                </label>
            </form>
        </Modal>
    )
}

/** The line that enrolls the agent, with its token, shown only this once. */
function EnrollDialog({token, server, onClose}: {token: NewToken; server: string; onClose: () => void}) {
    const [copied, setCopied] = useState(false)
    const command = `VertexAgent --server ${server.replace(/\/+$/, '')} --token ${token.token}`
    return (
        <Modal title={`Start ${token.agent.name}`} onClose={onClose} footer={<button type="button" className="button primary" onClick={onClose}>Done</button>}>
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
                <Banner tone="warning">Copy it now: the token won't be shown again. Anyone with it can take jobs as {token.agent.name}.</Banner>
                <p className="muted users-note">
                    If the machine reaches the server by another address, use that instead. The token doesn't expire; make a new one here or with <code>vx agent token {token.agent.name}</code>.
                </p>
            </div>
        </Modal>
    )
}

/** `vx agent label`: the admin's labels, as one editable list. */
function LabelsDialog({agent, onClose, onSaved}: {agent: Agent; onClose: () => void; onSaved: (agent: Agent) => void}) {
    const [labels, setLabels] = useState(agent.labels.join(', '))
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (busy) return
        setBusy(true)
        setError(undefined)
        try {
            onSaved(await call(host.PATCH('/api/agents/{name}', {params: {path: {name: agent.name}}, body: {enabled: null, labels: parseLabels(labels)}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title={`${agent.name}: labels`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="agent-labels-form" className="button primary" disabled={busy}>Save labels</button>
            </>
        }>
            <form id="agent-labels-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Labels</span>
                    <input value={labels} onChange={e => setLabels(e.target.value)} autoFocus spellCheck={false} autoComplete="off" placeholder="e.g. ue5, gpu"/>
                    <small>Separate them with commas or spaces. A job runs only on an agent with every label it asks for.</small>
                </label>
                {agent.reportedLabels.length > 0 && <p className="muted users-note">From the agent itself: {agent.reportedLabels.join(', ')}.</p>}
            </form>
        </Modal>
    )
}

/** One agent: its machine, labels and what it's doing. */
function AgentDialog({agent, onClose, onLabels}: {agent: Agent; onClose: () => void; onLabels: () => void}) {
    const job = agent.currentJob
    return (
        <Modal title={agent.name} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onLabels}>
                    <Icon name="tasks" size={14}/>
                    Edit labels
                </button>
                <button type="button" className="button primary" onClick={onClose}>Close</button>
            </>
        }>
            <dl className="agent-facts">
                <dt>Status</dt>
                <dd><StatusBadge agent={agent}/></dd>
                <dt>Job</dt>
                <dd>{job ? `#${job.number} ${job.kind} in ${job.project}/${job.branch}, requested by ${job.requestedBy} (${job.status})` : <span className="muted">None</span>}</dd>
                <dt>Machine</dt>
                <dd>{agent.host ? <span className="agent-machine">{agent.host} <SystemChips agent={agent}/></span> : <span className="muted">Never connected</span>}</dd>
                {agent.cores ? <><dt>Hardware</dt><dd>{plural(agent.cores, 'core')}{agent.memoryBytes ? `, ${formatBytes(agent.memoryBytes)} memory` : ''}</dd></> : null}
                <dt>Version</dt>
                <dd>{agent.version ?? <span className="muted">Unknown</span>}</dd>
                <dt>Labels</dt>
                <dd><Labels agent={agent}/></dd>
                <dt>Connected</dt>
                <dd>{agent.online ? <When at={agent.connectedAt}/> : <>No; last seen <When at={agent.lastSeenAt}/></>}</dd>
                <dt>Added</dt>
                <dd><When at={agent.createdAt}/></dd>
            </dl>
        </Modal>
    )
}
