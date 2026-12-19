import {type FormEvent, type KeyboardEvent, useMemo, useState} from 'react'
import {useSession} from '../../app/session'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {SplitPane} from '../../components/SplitPane'
import {Banner, DetailTabs, Modal, PaneHeader} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {formatDateTime, formatRelativeTime} from '../../lib/format'
import {errorText} from './errorText'
import {ConfirmDialog} from './shared'
import {UsersTabs} from './UsersLayout'

export type User = HostSchemas['UserDto']

const ROW_HEIGHT = 44

/**
 * Every user on the server, like `vx user list`, with `vx user add`, `disable`, `enable` and `admin` as buttons.
 * Server admins only.
 */
export function AccountsTab() {
    const {session, permissions, reloadPermissions} = useSession()
    const [reload, setReload] = useState(0)
    const [query, setQuery] = useState('')
    const [selected, setSelected] = useState<string>()
    const [adding, setAdding] = useState(false)
    const [notice, setNotice] = useState<string>()

    const users = useHostQuery(signal => call(host.GET('/api/users', {signal})), [reload])

    const needle = query.trim().toLocaleLowerCase()
    const visible = useMemo(() => (users.data ?? []).filter(u => needle.length === 0 ||
        u.username.toLocaleLowerCase().includes(needle) ||
        u.displayName.toLocaleLowerCase().includes(needle) ||
        u.email.toLocaleLowerCase().includes(needle)), [users.data, needle])

    const user = visible.find(u => u.username === selected) ?? visible[0]
    const activeIndex = user ? visible.indexOf(user) : -1
    const admins = (users.data ?? []).filter(u => u.isAdmin && !u.disabled).length

    const changed = (next: User, message: string) => {
        setNotice(message)
        setSelected(next.username)
        setReload(n => n + 1)
        if (next.username === session?.username) reloadPermissions()
    }

    const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
        if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
        event.preventDefault()
        const next = visible[activeIndex + (event.key === 'ArrowDown' ? 1 : -1)]
        if (next) setSelected(next.username)
    }

    const list = (
        <div className="users-pane">
            <UsersTabs/>
            <PaneHeader title="Users" count={users.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
                <button type="button" className="button small primary" onClick={() => setAdding(true)}>
                    <Icon name="plus" size={13}/>
                    Add user
                </button>
            </PaneHeader>
            <div className="changes-toolbar">
                <label className="filter">
                    <Icon name="search" size={13}/>
                    <input value={query} onChange={e => setQuery(e.target.value)} placeholder="Search usernames, names or emails"/>
                </label>
            </div>
            {users.error && <Banner tone="error">{users.error.message}</Banner>}
            {notice && <Banner tone="success" onDismiss={() => setNotice(undefined)}>{notice}</Banner>}
            <div className="users-columns" aria-hidden="true">
                <span/>
                <span>User</span>
                <span>Role</span>
                <span>Last login</span>
            </div>
            <div className="changes-list">
                {users.loading && !users.data ? (
                    <EmptyState icon="clock" title="Loading users…"/>
                ) : visible.length === 0 ? (
                    <EmptyState icon="users" title={needle ? 'No matching users' : 'No users'}>{needle ? 'Try another search.' : undefined}</EmptyState>
                ) : (
                    <VirtualList items={visible} rowHeight={ROW_HEIGHT} label="Users" activeIndex={activeIndex} onKeyDown={onKeyDown} render={(item, index) => (
                        <UserRow user={item} you={item.username === session?.username} active={index === activeIndex} onSelect={() => setSelected(item.username)}/>
                    )}/>
                )}
            </div>
        </div>
    )

    const detail = user ? (
        <DetailTabs label="User" tabs={[
            {id: 'details', label: 'Details', content: <UserDetail key={user.username} user={user} you={user.username === session?.username} lastAdmin={user.isAdmin && !user.disabled && admins <= 1} onChanged={changed}/>},
        ]}/>
    ) : (
        <EmptyState icon="users" title="Select a user"/>
    )

    return (
        <>
            <SplitPane id="users" list={list} detail={detail} initial={560} max={1100}/>
            {adding && permissions?.serverAdmin && (
                <AddUserDialog onClose={() => setAdding(false)} onAdded={added => {
                    setAdding(false)
                    changed(added, `Added ${added.username}${added.isAdmin ? ' as a server admin' : ''}. They can log in with 'vx login -u ${added.username}' or on this server's web page.`)
                }}/>
            )}
        </>
    )
}

function roleOf(user: User): {label: string; tone: string; title: string} {
    if (user.disabled) return {label: 'Disabled', tone: 'disabled', title: "Can't log in"}
    if (user.isAdmin) return {label: 'Server admin', tone: 'admin', title: 'Manages users and has admin access to every project'}
    if (user.isService) return {label: 'Service', tone: 'service', title: 'A service account for a program, with a token from vx service'}
    return {label: 'User', tone: 'user', title: 'Sees the projects they or their groups are granted'}
}

function UserRow({user, you, active, onSelect}: {user: User; you: boolean; active: boolean; onSelect: () => void}) {
    const role = roleOf(user)
    return (
        <div className={`users-row ${active ? 'active' : ''} ${user.disabled ? 'disabled' : ''}`} onClick={onSelect} role="option" aria-selected={active}>
            <Avatar person={{name: user.displayName}}/>
            <span className="users-name">
                <b>{user.displayName}{you && <em className="here-tag">You</em>}</b>
                <small>{user.username}{user.email ? ` · ${user.email}` : ''}</small>
            </span>
            <span><span className={`role-tag ${role.tone}`} title={role.title}>{role.label}</span></span>
            <time title={user.lastLoginAt ? formatDateTime(user.lastLoginAt) : undefined}>{user.lastLoginAt ? formatRelativeTime(user.lastLoginAt) : 'Never'}</time>
        </div>
    )
}

type Pending = {title: string; body: string; confirm: string; danger: boolean; change: HostSchemas['UpdateUserDto']; done: string}

function UserDetail({user, you, lastAdmin, onChanged}: {user: User; you: boolean; lastAdmin: boolean; onChanged: (user: User, message: string) => void}) {
    const [pending, setPending] = useState<Pending>()
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const role = roleOf(user)

    const apply = async (change: Pending) => {
        setBusy(true)
        setError(undefined)
        try {
            const next = await call(host.PATCH('/api/users', {params: {query: {username: user.username}}, body: change.change}))
            setPending(undefined)
            onChanged(next, change.done)
        } catch (e) {
            setPending(undefined)
            setError(errorText(e))
        } finally {
            setBusy(false)
        }
    }

    const admin: Pending = user.isAdmin
        ? {
            title: 'Remove server admin', confirm: 'Remove server admin', danger: true, change: {isAdmin: false, disabled: null}, done: `${user.username} is no longer a server admin.`,
            body: you
                ? 'You will no longer be able to manage users, or see projects you have no grant in. Another server admin can make you one again.'
                : `${user.displayName} will no longer manage users, and will only see the projects they or their groups are granted.`,
        }
        : {
            title: 'Make server admin', confirm: 'Make server admin', danger: false, change: {isAdmin: true, disabled: null}, done: `${user.username} is now a server admin.`,
            body: `${user.displayName} will manage users and groups and have admin access to every project on this server.`,
        }

    const disable: Pending = user.disabled
        ? {title: 'Enable user', confirm: 'Enable', danger: false, change: {disabled: false, isAdmin: null}, done: `Enabled ${user.username}.`, body: `${user.displayName} can log in again.`}
        : {
            title: 'Disable user', confirm: 'Disable', danger: true, change: {disabled: true, isAdmin: null}, done: `Disabled ${user.username}.`,
            body: you
                ? 'You will be logged out everywhere, including here, and can\'t log in again until a server admin enables you.'
                : `${user.displayName} can't log in any more, and every device they're logged in on stops working on its next command. Their revisions and grants stay.`,
        }

    return (
        <article className="detail">
            <header className="detail-header">
                <Avatar person={{name: user.displayName}}/>
                <div>
                    <h2>{user.displayName}</h2>
                    <p className="path">{user.username}{you ? ' · you' : ''}</p>
                </div>
            </header>
            {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
            <dl className="detail-facts">
                <dt>Role</dt>
                <dd><span className={`role-tag ${role.tone}`}>{role.label}</span> <span className="muted">{role.title}</span></dd>
                <dt>Username</dt>
                <dd><code>{user.username}</code></dd>
                <dt>Email</dt>
                <dd>{user.email || <span className="muted">None</span>}</dd>
                <dt>Added</dt>
                <dd title={formatDateTime(user.createdAt)}>{formatDateTime(user.createdAt)}</dd>
                <dt>Last login</dt>
                <dd>{user.lastLoginAt ? `${formatDateTime(user.lastLoginAt)} (${formatRelativeTime(user.lastLoginAt)})` : <span className="muted">Never</span>}</dd>
            </dl>
            <div className="detail-actions">
                {!user.isService && (
                    <button type="button" className="button" disabled={busy || (user.isAdmin && lastAdmin)} onClick={() => setPending(admin)}
                            title={user.isAdmin && lastAdmin ? 'The last server admin. Make someone else an admin first.' : undefined}>
                        <Icon name="settings" size={14}/>
                        {user.isAdmin ? 'Remove server admin' : 'Make server admin'}
                    </button>
                )}
                <button type="button" className={`button ${user.disabled ? '' : 'danger'}`} disabled={busy || (!user.disabled && lastAdmin)} onClick={() => setPending(disable)}
                        title={!user.disabled && lastAdmin ? 'The last server admin. Make someone else an admin first.' : undefined}>
                    <Icon name={user.disabled ? 'unlock' : 'lock'} size={14}/>
                    {user.disabled ? 'Enable' : 'Disable'}
                </button>
            </div>
            {lastAdmin && <p className="muted users-note">The last server admin can't be disabled or lose admin, so someone can always manage users.</p>}
            {user.isService && <p className="muted users-note">Service accounts log in with tokens from <code>vx service</code> and can't be server admins. Give them access to projects in the Access tab.</p>}
            {pending && (
                <ConfirmDialog title={pending.title} confirm={pending.confirm} danger={pending.danger} busy={busy} onConfirm={() => void apply(pending)} onClose={() => setPending(undefined)}>
                    {pending.body}
                </ConfirmDialog>
            )}
        </article>
    )
}

/** `vx user add`: a username, an initial password, and optionally a display name, email and server admin. */
function AddUserDialog({onClose, onAdded}: {onClose: () => void; onAdded: (user: User) => void}) {
    const [username, setUsername] = useState('')
    const [displayName, setDisplayName] = useState('')
    const [email, setEmail] = useState('')
    const [password, setPassword] = useState('')
    const [repeat, setRepeat] = useState('')
    const [admin, setAdmin] = useState(false)
    const [error, setError] = useState<string>()
    const [busy, setBusy] = useState(false)

    const mismatch = repeat.length > 0 && password !== repeat
    const ready = username.trim().length > 0 && password.length > 0 && password === repeat && !busy

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!ready) return
        setBusy(true)
        setError(undefined)
        try {
            onAdded(await call(host.POST('/api/users', {
                body: {username: username.trim(), password, displayName: displayName.trim() || null, email: email.trim() || null, isAdmin: admin},
            })))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title="Add a user" onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="add-user-form" className="button primary" disabled={!ready}>
                    <Icon name="plus" size={14}/>
                    Add user
                </button>
            </>
        }>
            <form id="add-user-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Username</span>
                    <input value={username} onChange={e => setUsername(e.target.value)} autoFocus spellCheck={false} autoComplete="off" maxLength={64}/>
                    <small>What they log in with. Letters, digits, '.', '-' and '_'.</small>
                </label>
                <label className="field">
                    <span>Display name <span className="muted">(optional)</span></span>
                    <input value={displayName} onChange={e => setDisplayName(e.target.value)} placeholder={username.trim() || undefined} autoComplete="off"/>
                </label>
                <label className="field">
                    <span>Email <span className="muted">(optional)</span></span>
                    <input type="email" value={email} onChange={e => setEmail(e.target.value)} autoComplete="off"/>
                </label>
                <label className="field">
                    <span>Initial password</span>
                    <input type="password" value={password} onChange={e => setPassword(e.target.value)} autoComplete="new-password"/>
                    <small>Tell them to change it with <code>vx passwd</code> after logging in.</small>
                </label>
                <label className="field">
                    <span>Repeat the password</span>
                    <input type="password" value={repeat} onChange={e => setRepeat(e.target.value)} autoComplete="new-password"/>
                    {mismatch && <small className="field-error">The passwords don't match.</small>}
                </label>
                <label className="check-field">
                    <input type="checkbox" checked={admin} onChange={e => setAdmin(e.target.checked)}/>
                    <span>Server admin <small className="muted">Manages users and has admin access to every project.</small></span>
                </label>
                <p className="muted users-note">A new user sees no projects until they, or a group they're in, get access in the Access tab.</p>
            </form>
        </Modal>
    )
}
