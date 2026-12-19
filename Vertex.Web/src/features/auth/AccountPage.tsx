import {type CSSProperties, type FormEvent, useEffect, useRef, useState} from 'react'
import {useNavigate} from 'react-router'
import {useSession} from '../../app/session'
import vertexIcon from '../../assets/vertex-icon.svg'
import {Icon} from '../../components/Icon'
import {Banner} from '../../components/ui'
import {call, hasDesktopHost, host, HostError, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {loginBackground} from './loginBackground'

type SavedServer = HostSchemas['ServerDto']

function message(error: unknown): string {
    return error instanceof HostError ? error.message : String(error)
}

/** `https://vertex.example.com` as `vertex.example.com`. */
function shortAddress(address: string): string {
    return address.replace(/^https?:\/\//, '')
}

/**
 * Log in, or, when logged in, see who you are and log out: one card in the middle of the screen, over the background
 * from `loginBackground()`. In the desktop app it's the same login as `vx login`, on any server from the list (or a new
 * one); in the browser it's a login to the server that served the page, kept in a cookie.
 */
export function AccountPage() {
    const {session} = useSession()
    // Logged in, but logging in to another server from the list.
    const [elsewhere, setElsewhere] = useState<string>()
    const showLogin = !session?.loggedIn || elsewhere !== undefined
    const background = loginBackground()

    return (
        <main className="login-screen" style={background ? {'--login-background': `url("${background}")`} as CSSProperties : undefined}>
            <section className="login-card">
                <div className="login-logo">
                    <img src={vertexIcon} alt="" width={24} height={24}/>
                    <span>Vertex</span>
                </div>
                {!session ? null : showLogin
                    ? <LoginForm initialServer={elsewhere ?? session.server} onCancel={elsewhere !== undefined ? () => setElsewhere(undefined) : undefined}
                                 onDone={() => setElsewhere(undefined)}/>
                    : <SignedIn onLoginElsewhere={setElsewhere}/>}
            </section>
            <footer className="login-footnote">{hasDesktopHost() ? 'Vertex Desktop' : 'Vertex'}</footer>
        </main>
    )
}

function LoginForm({initialServer, onCancel, onDone}: {initialServer: string; onCancel?: () => void; onDone: () => void}) {
    const {setSession} = useSession()
    const navigate = useNavigate()
    const desktop = hasDesktopHost()
    const [server, setServer] = useState(initialServer)
    const [username, setUsername] = useState('')
    const [password, setPassword] = useState('')
    const [showPassword, setShowPassword] = useState(false)
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const usernameInput = useRef<HTMLInputElement>(null)

    const handleSubmit = async (event: FormEvent<HTMLFormElement>) => {
        event.preventDefault()
        setBusy(true)
        setError(undefined)
        try {
            setSession(await call(host.POST('/api/session/login', {body: {server: desktop ? server : null, username, password}})))
            onDone()
            navigate('/')
        } catch (e) {
            setError(message(e))
        } finally {
            setBusy(false)
        }
    }

    // A server with a saved login needs no password: switching to it logs the app in.
    const pick = async (picked: SavedServer) => {
        setError(undefined)
        if (!picked.username || picked.current) {
            setServer(picked.address)
            usernameInput.current?.focus()
            return
        }
        try {
            setSession(await call(host.POST('/api/session/server', {body: {server: picked.address}})))
            onDone()
        } catch (e) {
            setError(message(e))
        }
    }

    return (
        <>
            <div className="login-heading">
                <h1>Log in</h1>
                <p>{desktop ? 'The app and the vx command line share this login.' : 'Use the same username and password as vx login.'}</p>
            </div>

            <form className="form login-form" onSubmit={handleSubmit}>
                {desktop ? (
                    <ServerPicker value={server} onPick={pick} onAdd={address => {
                        setServer(address)
                        usernameInput.current?.focus()
                    }}/>
                ) : null}
                <label className="field login-field">
                    <span>Username</span>
                    <span className="login-input">
                        <Icon name="user" size={17}/>
                        <input ref={usernameInput} value={username} onChange={e => setUsername(e.target.value)} autoComplete="username" autoFocus required/>
                    </span>
                </label>
                <label className="field login-field">
                    <span>Password</span>
                    <span className="login-input">
                        <Icon name="lock" size={17}/>
                        <input type={showPassword ? 'text' : 'password'} value={password} onChange={e => setPassword(e.target.value)} autoComplete="current-password"
                               required/>
                        <button type="button" className="login-reveal" onClick={() => setShowPassword(shown => !shown)}
                                aria-label={showPassword ? 'Hide password' : 'Show password'} title={showPassword ? 'Hide password' : 'Show password'}>
                            <Icon name={showPassword ? 'eye-off' : 'eye'} size={17}/>
                        </button>
                    </span>
                </label>
                {error && <Banner tone="error">{error}</Banner>}
                <button className="button primary login-submit" type="submit" disabled={busy}>{busy ? 'Logging in…' : 'Log in'}</button>
                {onCancel && <button type="button" className="button login-submit" onClick={onCancel}>Cancel</button>}
            </form>
            <p className="login-hint">No account yet? A server admin adds you with <code>vx user add</code>.</p>
        </>
    )
}

/**
 * The server to log in to, from the list of servers used before (desktop app only). Servers with a saved login say who
 * is logged in; **Add a server** takes a new address, which joins the list once a login there works.
 */
function ServerPicker({value, onPick, onAdd}: {value: string; onPick: (server: SavedServer) => void; onAdd: (address: string) => void}) {
    const [reload, setReload] = useState(0)
    const servers = useHostQuery(signal => call(host.GET('/api/session/servers', {signal})), [reload])
    const [open, setOpen] = useState(false)
    const [adding, setAdding] = useState(false)
    const [address, setAddress] = useState('')
    const [error, setError] = useState<string>()
    const root = useRef<HTMLDivElement>(null)

    useEffect(() => {
        if (!open) return
        const close = (event: MouseEvent | KeyboardEvent) => {
            if (event instanceof KeyboardEvent ? event.key === 'Escape' : !root.current?.contains(event.target as Node)) {
                setOpen(false)
                setAdding(false)
            }
        }
        document.addEventListener('mousedown', close)
        document.addEventListener('keydown', close)
        return () => {
            document.removeEventListener('mousedown', close)
            document.removeEventListener('keydown', close)
        }
    }, [open])

    const list = servers.data ?? []
    const selected = list.find(s => sameServer(s.address, value))

    const remove = async (server: SavedServer) => {
        setError(undefined)
        try {
            await call(host.DELETE('/api/session/servers', {params: {query: {server: server.address}}}))
            setReload(n => n + 1)
        } catch (e) {
            setError(message(e))
        }
    }

    const add = () => {
        const trimmed = address.trim()
        if (!trimmed) return
        onAdd(/^https?:\/\//i.test(trimmed) ? trimmed : `https://${trimmed}`)
        setAddress('')
        setAdding(false)
        setOpen(false)
    }

    return (
        <div className="field login-field" ref={root}>
            <span>Server</span>
            <button type="button" className={`login-input login-server ${open ? 'open' : ''}`} aria-expanded={open} onClick={() => setOpen(o => !o)}>
                <Icon name="cloud" size={17}/>
                <span className="login-server-text">
                    <b>{shortAddress(value) || 'Pick a server'}</b>
                    {selected?.username ? <small>Logged in as {selected.username}</small> : !selected && value ? <small>New server</small> : null}
                </span>
                <Icon name="chevron" size={15}/>
            </button>
            {open && (
                <div className="login-menu" role="listbox">
                    {list.length > 0 && <div className="menu-label">Servers</div>}
                    {list.map(server => (
                        <div key={server.address} className={`login-menu-row ${sameServer(server.address, value) ? 'selected' : ''}`}>
                            <button type="button" role="option" aria-selected={sameServer(server.address, value)} onClick={() => {
                                setOpen(false)
                                onPick(server)
                            }}>
                                <b>{shortAddress(server.address)}</b>
                                <small>{server.username ? `Logged in as ${server.username}` : 'Not logged in'}{server.current ? ' · in use' : ''}</small>
                            </button>
                            {!server.current && (
                                <button type="button" className="login-menu-remove" aria-label={`Remove ${shortAddress(server.address)} from the list`}
                                        title="Remove from the list" onClick={() => void remove(server)}>
                                    <Icon name="close" size={14}/>
                                </button>
                            )}
                        </div>
                    ))}
                    {error && <p className="login-menu-error">{error}</p>}
                    {adding ? (
                        <div className="login-menu-add">
                            <input autoFocus value={address} onChange={e => setAddress(e.target.value)} placeholder="vertex.example.com"
                                   onKeyDown={event => {
                                       if (event.key === 'Enter') {
                                           event.preventDefault()
                                           add()
                                       }
                                   }}/>
                            <button type="button" className="button primary small" onClick={add} disabled={!address.trim()}>Add</button>
                        </div>
                    ) : (
                        <button type="button" className="login-menu-new" onClick={() => setAdding(true)}>
                            <Icon name="plus" size={14}/>
                            Add a server
                        </button>
                    )}
                </div>
            )}
        </div>
    )
}

function sameServer(a: string, b: string): boolean {
    const normalize = (s: string) => s.trim().replace(/\/+$/, '').toLowerCase()
    return normalize(a) === normalize(b)
}

function SignedIn({onLoginElsewhere}: {onLoginElsewhere: (server: string) => void}) {
    const navigate = useNavigate()
    const {session, setSession} = useSession()
    const desktop = hasDesktopHost()
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const logOut = async () => {
        setBusy(true)
        setError(undefined)
        try {
            setSession(await call(host.POST('/api/session/logout')))
        } catch (e) {
            setError(message(e))
        } finally {
            setBusy(false)
        }
    }

    // Another server from the list: straight in with a saved login, otherwise to the login form for it.
    const pick = async (picked: SavedServer) => {
        if (picked.current) return
        setError(undefined)
        try {
            const next = await call(host.POST('/api/session/server', {body: {server: picked.address}}))
            setSession(next)
        } catch (e) {
            setError(message(e))
        }
    }

    return (
        <>
            <div className="login-heading">
                <h1>Welcome back, {session?.username}</h1>
                <p>Logged in on {shortAddress(session?.server ?? '')}.{desktop ? ' The vx command line uses the same login.' : ''}</p>
            </div>
            <div className="form login-form">
                {desktop && session && <ServerPicker value={session.server} onPick={pick} onAdd={onLoginElsewhere}/>}
                {error && <Banner tone="error">{error}</Banner>}
                <button type="button" className="button primary login-submit" onClick={() => navigate('/')}>Continue to Vertex</button>
                <button type="button" className="button login-submit" onClick={logOut} disabled={busy}>
                    <Icon name="logout" size={15}/>
                    {busy ? 'Logging out…' : 'Log out'}
                </button>
            </div>
        </>
    )
}
