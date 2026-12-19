import {type FormEvent, useMemo, useState} from 'react'
import {type AccessLevel, useSession} from '../../app/session'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, PaneHeader} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {plural} from '../../lib/format'
import {When} from './AccountsTab'
import {roleOf} from './roles'
import {errorText} from './errorText'
import {UsersTabs} from './UsersLayout'

type Grant = HostSchemas['AccessGrantDto']
type GrantLevel = Extract<AccessLevel, 'Read' | 'Write' | 'Manage'>

/** A change that needs a yes first: revoking a grant, or lowering your own manage (you'd lose this tab). */
type Pending = {grant: Grant; level?: GrantLevel}

const ROW_HEIGHT = 52

/** The levels a grant can give, lowest first, as `vx access grant` describes them. */
const LEVELS: ReadonlyArray<{level: GrantLevel; text: string}> = [
    {level: 'Read', text: 'Sync files and view history'},
    {level: 'Write', text: 'Read, plus submit revisions and lock files'},
    {level: 'Manage', text: "Write, plus manage this project's access and branches, and release anyone's locks"},
]

const LEVEL_HINT = LEVELS.map(l => `${l.level}: ${l.text}.`).join('\n')

/**
 * Who can do what in the selected project, like `vx access`: give access with the form at the top
 * (`vx access grant`), change a level with the row's dropdown, and revoke with the row's button (`vx access revoke`).
 * For people with manage access to the project, and server admins.
 */
export function AccessTab() {
    const {project, session, permissions, reloadPermissions} = useSession()
    const [reload, setReload] = useState(0)
    const [notice, setNotice] = useState<string>()
    const [error, setError] = useState<string>()
    const [busy, setBusy] = useState<string>()
    const [pending, setPending] = useState<Pending>()

    const grants = useHostQuery(
        signal => project ? call(host.GET('/api/projects/{projectId}/access', {params: {path: {projectId: project.id}}, signal})) : Promise.resolve([]),
        [project?.id, reload],
    )

    // Names to pick from: groups for everyone, users only for server admins (only they can list users).
    const groups = useHostQuery(signal => call(host.GET('/api/groups', {signal})), [])
    const users = useHostQuery(signal => permissions?.serverAdmin ? call(host.GET('/api/users', {signal})) : Promise.resolve([]), [permissions?.serverAdmin])

    if (!project) return <EmptyState icon="users" title="No project">Pick a project in the top bar to manage who can use it.</EmptyState>

    const list = grants.data ?? []
    const isYou = (grant: Grant) => grant.kind === 'User' && grant.name === session?.username
    // Lowering or removing your own manage grant can lock you out of this tab (server admins keep access anyway).
    const locksYouOut = (grant: Grant) => isYou(grant) && grant.level === 'Manage' && !permissions?.serverAdmin

    const changed = (message: string) => {
        setNotice(message)
        setError(undefined)
        setReload(n => n + 1)
        // Your own grant (or a group's you're in) may change what you can manage here; losing manage sends the
        // section's guard home.
        reloadPermissions()
    }

    const run = async (grant: Grant, work: () => Promise<unknown>, message: string) => {
        setBusy(grant.name)
        setError(undefined)
        try {
            await work()
            changed(message)
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(undefined)
            setPending(undefined)
        }
    }

    const setLevel = (grant: Grant, level: GrantLevel) => run(grant,
        () => call(host.PUT('/api/projects/{projectId}/access', {params: {path: {projectId: project.id}}, body: {name: grant.name, level}})),
        `${grant.name} now has ${level.toLowerCase()} access to ${project.name}.`)

    const revoke = (grant: Grant) => run(grant,
        () => call(host.DELETE('/api/projects/{projectId}/access', {params: {path: {projectId: project.id}, query: {name: grant.name}}})),
        `Revoked ${grant.name}'s access to ${project.name}.`)

    const choose = (grant: Grant, level: GrantLevel) => {
        if (level === grant.level) return
        if (locksYouOut(grant)) setPending({grant, level})
        else void setLevel(grant, level)
    }

    return (
        <div className="users-pane access-pane">
            <UsersTabs/>
            <PaneHeader title={`Access to ${project.name}`} count={grants.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
            </PaneHeader>
            <GrantForm projectId={project.id} projectName={project.name} names={[
                ...(groups.data ?? []).map(g => ({name: g.name, hint: `group · ${plural(g.members, 'member')}`})),
                ...(users.data ?? []).filter(u => !u.disabled).map(u => ({name: u.username, hint: u.displayName === u.username ? 'user' : `user · ${u.displayName}`})),
            ]} onGranted={(granted, replaced) => changed(
                replaced
                    ? `${granted.kind === 'Group' ? 'Group' : 'User'} ${granted.name} now has ${granted.level.toLowerCase()} access to ${project.name}.`
                    : `Gave ${granted.kind === 'Group' ? 'group' : 'user'} ${granted.name} ${granted.level.toLowerCase()} access to ${project.name}.`)} existing={list}/>
            {grants.error && <Banner tone="error">{grants.error.message}</Banner>}
            {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
            {notice && <Banner tone="success" onDismiss={() => setNotice(undefined)}>{notice}</Banner>}
            <p className="users-hint muted">
                Only these users and groups, and server admins, can see {project.name}. {LEVELS.map(l => <span key={l.level}><b>{l.level}</b>: {l.text}. </span>)}
            </p>
            <div className="users-columns access" aria-hidden="true">
                <span/>
                <span>User or group</span>
                <span>Type</span>
                <span>Last login</span>
                <span>Granted</span>
                <span>Access</span>
                <span/>
            </div>
            <div className="changes-list">
                {grants.loading && !grants.data ? (
                    <EmptyState icon="clock" title="Loading access…"/>
                ) : list.length === 0 ? (
                    <EmptyState icon="users" title="Nobody has access yet">Give a user or group access above.</EmptyState>
                ) : (
                    <VirtualList items={list} rowHeight={ROW_HEIGHT} label="Access" render={item => (
                        <GrantRow grant={item} you={isYou(item)} busy={busy === item.name} onLevel={level => choose(item, level)} onRevoke={() => setPending({grant: item})}/>
                    )}/>
                )}
            </div>
            {pending && (
                <ConfirmDialog
                    title={pending.level ? `Change your access to ${pending.level}` : `Revoke ${pending.grant.name}'s access`}
                    confirm={pending.level ? 'Change' : 'Revoke'} danger busy={busy !== undefined}
                    onConfirm={() => void (pending.level ? setLevel(pending.grant, pending.level) : revoke(pending.grant))}
                    onClose={() => setPending(undefined)}>
                    {describe(pending, project.name, locksYouOut(pending.grant))}
                </ConfirmDialog>
            )}
        </div>
    )
}

function describe({grant, level}: Pending, projectName: string, locksYouOut: boolean): string {
    if (level) return `You will no longer manage ${projectName}'s access, unless a group you're in gives you manage.`
    if (locksYouOut) return `You will lose access to ${projectName}, unless a group you're in gives you some. Someone with manage access would have to give it back.`
    return grant.kind === 'Group'
        ? `The group ${grant.name} will no longer have access to ${projectName}. Members keep any access from their own grant or other groups.`
        : `The user ${grant.name} will no longer have access to ${projectName}, unless a group they're in gives them some.`
}

function GrantForm({projectId, projectName, names, existing, onGranted}: {
    projectId: string
    projectName: string
    names: ReadonlyArray<{name: string; hint: string}>
    existing: readonly Grant[]
    onGranted: (grant: Grant, replaced: boolean) => void
}) {
    const [name, setName] = useState('')
    const [level, setLevel] = useState<GrantLevel>('Write')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const options = useMemo(() => [...names].sort((a, b) => a.name.localeCompare(b.name, undefined, {sensitivity: 'base'})), [names])
    const current = existing.find(g => g.name.toLocaleLowerCase() === name.trim().toLocaleLowerCase())

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!name.trim() || busy) return
        setBusy(true)
        setError(undefined)
        try {
            const granted = await call(host.PUT('/api/projects/{projectId}/access', {params: {path: {projectId}}, body: {name: name.trim(), level}}))
            setName('')
            onGranted(granted, current !== undefined)
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
        }
    }

    return (
        <form className="grant-form" onSubmit={submit} aria-label={`Give access to ${projectName}`}>
            <div className="grant-row">
                <label className="filter">
                    <Icon name="plus" size={13}/>
                    <input value={name} onChange={e => setName(e.target.value)} list="grant-names" placeholder="User or group name" spellCheck={false} autoComplete="off"/>
                </label>
                <datalist id="grant-names">
                    {options.map(o => <option key={o.name} value={o.name}>{o.hint}</option>)}
                </datalist>
                <select className="grant-level" title={LEVEL_HINT} value={level} onChange={e => setLevel(e.target.value as GrantLevel)} aria-label="Level">
                    {LEVELS.map(l => <option key={l.level} value={l.level}>{l.level}</option>)}
                </select>
                <button type="submit" className="button primary" disabled={!name.trim() || busy}>{current ? 'Change' : 'Give access'}</button>
            </div>
            {current && !error && <small className="muted">{current.name} has {current.level.toLowerCase()} access now; this replaces it.</small>}
            {error && <small className="field-error">{error}</small>}
        </form>
    )
}

function GrantRow({grant, you, busy, onLevel, onRevoke}: {
    grant: Grant
    you: boolean
    busy: boolean
    onLevel: (level: GrantLevel) => void
    onRevoke: () => void
}) {
    const type = grant.kind === 'Group'
        ? {label: 'Group', tone: 'group', title: 'A group: its members get this access'}
        : roleOf(grant)
    return (
        <div className="users-row access">
            {grant.kind === 'Group' ? <span className="group-badge"><Icon name="users" size={13}/></span> : <Avatar person={{name: grant.name}}/>}
            <span className="users-name">
                <b>{grant.name}{you && <em className="here-tag">You</em>}</b>
                <small>{grant.kind === 'Group' ? `${plural(grant.members, 'member')}: applies to all of them` : grant.displayName && grant.displayName !== grant.name ? grant.displayName : 'User'}</small>
            </span>
            <span><span className={`role-tag ${type.tone}`} title={type.title}>{type.label}</span></span>
            <span title={grant.kind === 'Group' ? 'The latest login of any member' : undefined}><When at={grant.lastLoginAt}/></span>
            <span className="granted">
                {grant.grantedAt ? <When at={grant.grantedAt}/> : <time className="muted" title="Given before Vertex recorded when">—</time>}
                {grant.grantedBy && <small>by {grant.grantedBy}</small>}
            </span>
            <select className={`grant-level level-${grant.level.toLowerCase()}`} value={grant.level} disabled={busy} title={LEVEL_HINT}
                    aria-label={`${grant.name}'s access`} onChange={e => onLevel(e.target.value as GrantLevel)}>
                {LEVELS.map(l => <option key={l.level} value={l.level}>{l.level}</option>)}
            </select>
            <button type="button" className="icon-button revoke" title={`Revoke ${grant.name}'s access`} aria-label={`Revoke ${grant.name}'s access`} disabled={busy} onClick={onRevoke}>
                <Icon name="close" size={14}/>
            </button>
        </div>
    )
}
