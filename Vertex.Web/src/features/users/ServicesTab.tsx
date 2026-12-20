import {type FormEvent, useState} from 'react'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, ContextMenu, type MenuItem, Modal, PaneHeader} from '../../components/ui'
import {useMenuAt} from '../../components/useMenuAt'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {plural} from '../../lib/format'
import {When} from './AccountsTab'
import {errorText} from './errorText'
import {UsersTabs} from './UsersLayout'

type Service = HostSchemas['ServiceDto']
type NewToken = HostSchemas['NewServiceTokenDto']

const ROW_HEIGHT = 48

type Pending = {title: string; body: string; confirm: string; run: () => Promise<unknown>; done: string}

/**
 * Service accounts, like `vx service`: users for programs such as VertexMirror or a build agent, with tokens that last
 * until revoked. Create one (its first token is shown once), make more tokens to rotate, revoke them, or disable the
 * account. Click a service for its tokens. Server admins only.
 */
export function ServicesTab() {
    const [reload, setReload] = useState(0)
    const [notice, setNotice] = useState<string>()
    const [error, setError] = useState<string>()
    const [creating, setCreating] = useState(false)
    const [tokenFor, setTokenFor] = useState<string>()
    const [secret, setSecret] = useState<NewToken>()
    const [open, setOpen] = useState<string>()
    const [pending, setPending] = useState<Pending>()
    const [busy, setBusy] = useState(false)

    const services = useHostQuery(signal => call(host.GET('/api/services', {signal})), [reload])
    const shown = services.data?.find(s => s.username === open)

    const run = async (change: Pending) => {
        setBusy(true)
        setError(undefined)
        try {
            await change.run()
            setNotice(change.done)
            setReload(n => n + 1)
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
            setPending(undefined)
        }
    }

    const ask = {
        revokeAll: (service: Service) => setPending({
            title: `Revoke ${service.username}'s tokens`, confirm: 'Revoke all', done: `Revoked every token of ${service.username}.`,
            body: `Programs using ${service.username} fail on their next call until they get a new token. The account and its access stay.`,
            run: () => call(host.DELETE('/api/services/{name}/tokens', {params: {path: {name: service.username}}})),
        }),
        revoke: (service: Service, token: HostSchemas['ServiceTokenDto']) => setPending({
            title: `Revoke the ${token.name} token`, confirm: 'Revoke', done: `Revoked ${service.username}'s ${token.name} token.`,
            body: `Whatever uses this token fails on its next call. ${service.username}'s other tokens keep working.`,
            run: () => call(host.DELETE('/api/services/{name}/tokens/{tokenId}', {params: {path: {name: service.username, tokenId: token.id}}})),
        }),
        disable: (service: Service) => setPending(service.disabled
            ? {
                title: `Enable ${service.username}`, confirm: 'Enable', done: `Enabled ${service.username}.`, body: 'Its tokens work again.',
                run: () => call(host.PATCH('/api/users', {params: {query: {username: service.username}}, body: {disabled: false, isAdmin: null}})),
            }
            : {
                title: `Disable ${service.username}`, confirm: 'Disable', done: `Disabled ${service.username}.`,
                body: 'Every token stops working at once. Its tokens and access stay, so enabling it brings it back.',
                run: () => call(host.PATCH('/api/users', {params: {query: {username: service.username}}, body: {disabled: true, isAdmin: null}})),
            }),
    }

    return (
        <div className="users-pane">
            <UsersTabs/>
            <PaneHeader title="Services" count={services.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
                <button type="button" className="button small primary" onClick={() => setCreating(true)}>
                    <Icon name="plus" size={13}/>
                    New service
                </button>
            </PaneHeader>
            {services.error && <Banner tone="error">{services.error.message}</Banner>}
            {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
            {notice && <Banner tone="success" onDismiss={() => setNotice(undefined)}>{notice}</Banner>}
            <p className="users-hint muted">For programs, not people: they log in with a token that lasts until revoked, can't be server admins, and get access to projects in the Access tab.</p>
            <div className="users-columns services" aria-hidden="true">
                <span/>
                <span>Service</span>
                <span>Tokens</span>
                <span>Last used</span>
                <span>Created</span>
                <span/>
            </div>
            <div className="changes-list">
                {services.loading && !services.data ? (
                    <EmptyState icon="clock" title="Loading services…"/>
                ) : (services.data ?? []).length === 0 ? (
                    <EmptyState icon="bot" title="No service accounts">Make one for a build agent, a mirror or any other program that talks to Vertex.</EmptyState>
                ) : (
                    <VirtualList items={services.data!} rowHeight={ROW_HEIGHT} label="Services" render={item => (
                        <ServiceRow service={item} busy={busy} onOpen={() => setOpen(item.username)} onNewToken={() => setTokenFor(item.username)}
                                    onRevokeAll={() => ask.revokeAll(item)} onDisable={() => ask.disable(item)}/>
                    )}/>
                )}
            </div>
            {creating && (
                <NewServiceDialog onClose={() => setCreating(false)} onCreated={token => {
                    setCreating(false)
                    setSecret(token)
                    setReload(n => n + 1)
                }}/>
            )}
            {tokenFor && (
                <NewTokenDialog service={tokenFor} onClose={() => setTokenFor(undefined)} onCreated={token => {
                    setTokenFor(undefined)
                    setSecret(token)
                    setReload(n => n + 1)
                }}/>
            )}
            {secret && <SecretDialog token={secret} onClose={() => setSecret(undefined)}/>}
            {shown && !pending && !tokenFor && !secret && (
                <TokensDialog service={shown} busy={busy} onClose={() => setOpen(undefined)} onRevoke={token => ask.revoke(shown, token)} onNewToken={() => setTokenFor(shown.username)}/>
            )}
            {pending && (
                <ConfirmDialog title={pending.title} confirm={pending.confirm} danger busy={busy} onConfirm={() => void run(pending)} onClose={() => setPending(undefined)}>
                    {pending.body}
                </ConfirmDialog>
            )}
        </div>
    )
}

function ServiceRow({service, busy, onOpen, onNewToken, onRevokeAll, onDisable}: {
    service: Service
    busy: boolean
    onOpen: () => void
    onNewToken: () => void
    onRevokeAll: () => void
    onDisable: () => void
}) {
    const menu = useMenuAt()
    const items: MenuItem[] = [
        {label: 'Show tokens', icon: 'key', onClick: onOpen},
        {label: 'New token…', icon: 'plus', onClick: onNewToken, disabled: busy},
        {label: 'Revoke all tokens…', icon: 'trash', danger: true, onClick: onRevokeAll, disabled: busy || service.tokens.length === 0},
        'separator',
        {label: service.disabled ? 'Enable' : 'Disable…', icon: service.disabled ? 'unlock' : 'lock', danger: !service.disabled, onClick: onDisable, disabled: busy},
    ]
    return (
        <div className={`users-row services clickable ${service.disabled ? 'disabled' : ''}`} role="row" onClick={onOpen} title={`Show ${service.username}'s tokens`}>
            <span className="group-badge service"><Icon name="bot" size={14}/></span>
            <span className="users-name">
                <b>{service.displayName}{service.disabled && <span className="role-tag disabled">Disabled</span>}</b>
                <small>{service.username}</small>
            </span>
            <span>{plural(service.tokens.length, 'token')}</span>
            <When at={service.lastUsedAt}/>
            <When at={service.createdAt}/>
            <button type="button" className="icon-button row-menu" aria-label={`Actions for ${service.username}`} title="Actions" aria-expanded={menu.at !== undefined}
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

/** `vx service create`: a name, a display name, and a label for the first token. */
function NewServiceDialog({onClose, onCreated}: {onClose: () => void; onCreated: (token: NewToken) => void}) {
    const [name, setName] = useState('')
    const [displayName, setDisplayName] = useState('')
    const [label, setLabel] = useState('')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!name.trim() || busy) return
        setBusy(true)
        setError(undefined)
        try {
            onCreated(await call(host.POST('/api/services', {body: {name: name.trim(), displayName: displayName.trim() || null, tokenLabel: label.trim() || null}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title="New service account" onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="new-service-form" className="button primary" disabled={!name.trim() || busy}>
                    <Icon name="bot" size={14}/>
                    Create service
                </button>
            </>
        }>
            <form id="new-service-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Name</span>
                    <input value={name} onChange={e => setName(e.target.value)} autoFocus spellCheck={false} autoComplete="off" maxLength={64} placeholder="e.g. build-agent"/>
                    <small>What it logs in as, shown in history. Letters, digits, '.', '-' and '_'.</small>
                </label>
                <label className="field">
                    <span>Display name <span className="muted">(optional)</span></span>
                    <input value={displayName} onChange={e => setDisplayName(e.target.value)} placeholder={name.trim() || undefined} autoComplete="off"/>
                </label>
                <label className="field">
                    <span>First token's label <span className="muted">(optional)</span></span>
                    <input value={label} onChange={e => setLabel(e.target.value)} placeholder="default" autoComplete="off"/>
                    <small>Where the token will be used, e.g. "CI runner 1", so you know which to revoke later.</small>
                </label>
            </form>
        </Modal>
    )
}

/** `vx service token`: another token, e.g. to rotate one without downtime. */
function NewTokenDialog({service, onClose, onCreated}: {service: string; onClose: () => void; onCreated: (token: NewToken) => void}) {
    const [label, setLabel] = useState('')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (busy) return
        setBusy(true)
        setError(undefined)
        try {
            onCreated(await call(host.POST('/api/services/{name}/tokens', {params: {path: {name: service}}, body: {label: label.trim() || null}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title={`New token for ${service}`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="new-token-form" className="button primary" disabled={busy}>
                    <Icon name="key" size={14}/>
                    Make token
                </button>
            </>
        }>
            <form id="new-token-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Label <span className="muted">(optional)</span></span>
                    <input value={label} onChange={e => setLabel(e.target.value)} autoFocus placeholder="default" autoComplete="off"/>
                    <small>Where it will be used. The service's other tokens keep working.</small>
                </label>
            </form>
        </Modal>
    )
}

/** A new token's secret, shown only this once, with a Copy button. */
function SecretDialog({token, onClose}: {token: NewToken; onClose: () => void}) {
    const [copied, setCopied] = useState(false)
    return (
        <Modal title={`Token for ${token.service}`} onClose={onClose} footer={<button type="button" className="button primary" onClick={onClose}>Done</button>}>
            <div className="form">
                <Banner tone="warning">Copy it now: it won't be shown again. Anyone with it can act as {token.service}.</Banner>
                <div className="secret-box">
                    <code>{token.token}</code>
                    <button type="button" className="button small" onClick={() => {
                        void navigator.clipboard.writeText(token.token).then(() => setCopied(true))
                    }}>
                        <Icon name={copied ? 'check' : 'copy'} size={13}/>
                        {copied ? 'Copied' : 'Copy'}
                    </button>
                </div>
                <p className="muted users-note">Give it to the program, e.g. as the token in the mirror's <code>config.yml</code>. It doesn't expire; revoke it here when it's no longer needed. Give the service access to projects in the Access tab.</p>
            </div>
        </Modal>
    )
}

/** A service's tokens: label, created, last used, and revoke. */
function TokensDialog({service, busy, onClose, onRevoke, onNewToken}: {
    service: Service
    busy: boolean
    onClose: () => void
    onRevoke: (token: HostSchemas['ServiceTokenDto']) => void
    onNewToken: () => void
}) {
    return (
        <Modal title={`${service.username}: tokens`} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onNewToken} disabled={busy}>
                    <Icon name="plus" size={14}/>
                    New token
                </button>
                <button type="button" className="button primary" onClick={onClose}>Close</button>
            </>
        }>
            <ul className="dialog-list">
                {service.tokens.length === 0 ? (
                    <li className="empty">No tokens: {service.username} can't log in until it gets one.</li>
                ) : service.tokens.map(token => (
                    <li key={token.id}>
                        <Icon name="key" size={14}/>
                        <span className="users-name">
                            <b>{token.name}</b>
                            <small>Made <When at={token.createdAt}/></small>
                        </span>
                        <span className="muted">used <When at={token.lastUsedAt}/></span>
                        <button type="button" className="icon-button revoke" title={`Revoke ${token.name}`} aria-label={`Revoke ${token.name}`} disabled={busy} onClick={() => onRevoke(token)}>
                            <Icon name="trash" size={14}/>
                        </button>
                    </li>
                ))}
            </ul>
        </Modal>
    )
}
