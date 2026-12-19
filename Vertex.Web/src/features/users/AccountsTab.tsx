import {type FormEvent, useMemo, useState} from 'react'
import {useSession} from '../../app/session'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, ContextMenu, type MenuItem, Modal, PaneHeader} from '../../components/ui'
import {useMenuAt} from '../../components/useMenuAt'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {formatDateTime, formatRelativeTime} from '../../lib/format'
import {errorText} from './errorText'
import {roleOf} from './roles'
import {UsersTabs} from './UsersLayout'

export type User = HostSchemas['UserDto']

const ROW_HEIGHT = 48

type Pending = {title: string; body: string; confirm: string; danger: boolean; user: User; change: HostSchemas['UpdateUserDto']; done: string}

/**
 * Every user on the server, like `vx user list`, with `vx user add`, `disable`, `enable` and `admin` in each row's
 * menu. One full-width table, laid out like the Access tab. Server admins only.
 */
export function AccountsTab() {
    const {session, permissions, reloadPermissions} = useSession()
    const [reload, setReload] = useState(0)
    const [query, setQuery] = useState('')
    const [adding, setAdding] = useState(false)
    const [notice, setNotice] = useState<string>()
    const [error, setError] = useState<string>()
    const [pending, setPending] = useState<Pending>()
    const [busy, setBusy] = useState(false)

    const users = useHostQuery(signal => call(host.GET('/api/users', {signal})), [reload])

    const needle = query.trim().toLocaleLowerCase()
    const visible = useMemo(() => (users.data ?? []).filter(u => needle.length === 0 ||
        u.username.toLocaleLowerCase().includes(needle) ||
        u.displayName.toLocaleLowerCase().includes(needle) ||
        u.email.toLocaleLowerCase().includes(needle)), [users.data, needle])

    const admins = (users.data ?? []).filter(u => u.isAdmin && !u.disabled).length

    const changed = (next: User, message: string) => {
        setNotice(message)
        setError(undefined)
        setReload(n => n + 1)
        if (next.username === session?.username) reloadPermissions()
    }

    const apply = async (change: Pending) => {
        setBusy(true)
        setError(undefined)
        try {
            const next = await call(host.PATCH('/api/users', {params: {query: {username: change.user.username}}, body: change.change}))
            changed(next, change.done)
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
            setPending(undefined)
        }
    }

    return (
        <div className="users-pane">
            <UsersTabs/>
            <PaneHeader title="Users" count={users.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
                <button type="button" className="button small primary" onClick={() => setAdding(true)}>
                    <Icon name="user-plus" size={13}/>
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
            {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
            {notice && <Banner tone="success" onDismiss={() => setNotice(undefined)}>{notice}</Banner>}
            <div className="users-columns accounts" aria-hidden="true">
                <span/>
                <span>User</span>
                <span>Role</span>
                <span>Added</span>
                <span>Last login</span>
                <span/>
            </div>
            <div className="changes-list">
                {users.loading && !users.data ? (
                    <EmptyState icon="clock" title="Loading users…"/>
                ) : visible.length === 0 ? (
                    <EmptyState icon="users" title={needle ? 'No matching users' : 'No users'}>{needle ? 'Try another search.' : undefined}</EmptyState>
                ) : (
                    <VirtualList items={visible} rowHeight={ROW_HEIGHT} label="Users" render={item => (
                        <UserRow user={item} you={item.username === session?.username} busy={busy} lastAdmin={item.isAdmin && !item.disabled && admins <= 1}
                                 onAsk={setPending}/>
                    )}/>
                )}
            </div>
            {pending && (
                <ConfirmDialog title={pending.title} confirm={pending.confirm} danger={pending.danger} busy={busy} onConfirm={() => void apply(pending)} onClose={() => setPending(undefined)}>
                    {pending.body}
                </ConfirmDialog>
            )}
            {adding && permissions?.serverAdmin && (
                <AddUserDialog onClose={() => setAdding(false)} onAdded={added => {
                    setAdding(false)
                    changed(added, `Added ${added.username}${added.isAdmin ? ' as a server admin' : ''}. They can log in with 'vx login -u ${added.username}' or on this server's web page.`)
                }}/>
            )}
        </div>
    )
}

/** A date as a short relative time, with the full date on hover, or `none` without one. */
export function When({at, none = 'Never'}: {at: number | null | undefined; none?: string}) {
    return at ? <time title={formatDateTime(at)}>{formatRelativeTime(at)}</time> : <time className="muted">{none}</time>
}

const LAST_ADMIN = 'The last server admin. Make someone else an admin first, so someone can always manage users.'

function UserRow({user, you, busy, lastAdmin, onAsk}: {user: User; you: boolean; busy: boolean; lastAdmin: boolean; onAsk: (pending: Pending) => void}) {
    const role = roleOf(user)
    const menu = useMenuAt()

    const admin: Pending = user.isAdmin
        ? {
            user, title: 'Remove server admin', confirm: 'Remove server admin', danger: true, change: {isAdmin: false, disabled: null}, done: `${user.username} is no longer a server admin.`,
            body: you
                ? 'You will no longer be able to manage users, or see projects you have no grant in. Another server admin can make you one again.'
                : `${user.displayName} will no longer manage users, and will only see the projects they or their groups are granted.`,
        }
        : {
            user, title: 'Make server admin', confirm: 'Make server admin', danger: false, change: {isAdmin: true, disabled: null}, done: `${user.username} is now a server admin.`,
            body: `${user.displayName} will manage users and groups and have admin access to every project on this server.`,
        }

    const disable: Pending = user.disabled
        ? {user, title: 'Enable user', confirm: 'Enable', danger: false, change: {disabled: false, isAdmin: null}, done: `Enabled ${user.username}.`, body: `${user.displayName} can log in again.`}
        : {
            user, title: 'Disable user', confirm: 'Disable', danger: true, change: {disabled: true, isAdmin: null}, done: `Disabled ${user.username}.`,
            body: you
                ? 'You will be logged out everywhere, including here, and can\'t log in again until a server admin enables you.'
                : `${user.displayName} can't log in any more, and every device they're logged in on stops working on its next command. Their revisions and grants stay.`,
        }

    const items: MenuItem[] = [
        ...(!user.isService ? [{label: user.isAdmin ? 'Remove server admin' : 'Make server admin', icon: 'shield' as const, disabled: busy || (user.isAdmin && lastAdmin), onClick: () => onAsk(admin)}] : []),
        {label: user.disabled ? 'Enable' : 'Disable', icon: user.disabled ? 'unlock' : 'lock', danger: !user.disabled, disabled: busy || (!user.disabled && lastAdmin), onClick: () => onAsk(disable)},
    ]

    return (
        <div className={`users-row accounts ${user.disabled ? 'disabled' : ''}`} role="row">
            <Avatar person={{name: user.displayName}}/>
            <span className="users-name">
                <b>{user.displayName}{you && <em className="here-tag">You</em>}</b>
                <small>{user.username}{user.email ? ` · ${user.email}` : ''}</small>
            </span>
            <span><span className={`role-tag ${role.tone}`} title={role.title}>{role.label}</span></span>
            <When at={user.createdAt}/>
            <When at={user.lastLoginAt}/>
            <button type="button" className="icon-button row-menu" aria-label={`Actions for ${user.username}`} title={lastAdmin ? LAST_ADMIN : 'Actions'}
                    aria-expanded={menu.at !== undefined} onClick={event => (menu.at ? menu.close() : menu.open(event))}>
                <Icon name="more" size={15}/>
            </button>
            {menu.at && <ContextMenu x={menu.at.x} y={menu.at.y} items={items} onClose={menu.close}/>}
        </div>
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
