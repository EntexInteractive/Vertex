import {type ReactNode, useEffect, useRef, useState} from 'react'
import {EmptyState} from './EmptyState'
import {Icon, type IconName} from './Icon'

/** A compact header at the top of a pane: title, a count, and actions on the right. */
export function PaneHeader({title, count, children}: {title: string; count?: number | string; children?: ReactNode}) {
    return (
        <header className="pane-header">
            <h2>
                {title}
                {count !== undefined && <span className="count">{typeof count === 'number' ? count.toLocaleString() : count}</span>}
            </h2>
            <div className="pane-actions">{children}</div>
        </header>
    )
}

/** How long the icon spins at least after a click, so a fast refresh still shows it happened. */
const REFRESH_MIN_SPIN_MS = 600

/**
 * The refresh button in a pane header. Its icon spins while `loading` (the request is under way), and for a moment
 * after each click even when the answer comes back at once.
 */
export function RefreshButton({loading, onClick, disabled, title = 'Refresh', label = 'Refresh'}: {
    loading: boolean
    onClick: () => void
    disabled?: boolean
    title?: string
    label?: string
}) {
    const [clicked, setClicked] = useState(false)
    const timer = useRef<number>(undefined)
    useEffect(() => () => window.clearTimeout(timer.current), [])

    const spinning = (loading || clicked) && !disabled
    return (
        <button type="button" className={spinning ? 'icon-button busy' : 'icon-button'} title={spinning ? 'Refreshing…' : title} aria-label={label}
                aria-busy={spinning} disabled={disabled} onClick={() => {
                    window.clearTimeout(timer.current)
                    setClicked(true)
                    timer.current = window.setTimeout(() => setClicked(false), REFRESH_MIN_SPIN_MS)
                    onClick()
                }}>
            <Icon name="refresh" size={15}/>
        </button>
    )
}

/** A keyboard key, e.g. <Kbd>Ctrl</Kbd>. */
export function Kbd({children}: {children: ReactNode}) {
    return <kbd className="kbd">{children}</kbd>
}

/** A bar for a running phase; indeterminate while `total` is unknown. */
export function ProgressBar({done, total}: {done: number; total: number}) {
    const fraction = total > 0 ? Math.min(1, done / total) : undefined
    return (
        <span className={`progress-bar ${fraction === undefined ? 'indeterminate' : ''}`} role="progressbar" aria-valuenow={fraction === undefined ? undefined : Math.round(fraction * 100)}>
            <i style={fraction === undefined ? undefined : {width: `${fraction * 100}%`}}/>
        </span>
    )
}

type BannerTone = 'info' | 'warning' | 'error' | 'success'

/** A message across the top of a pane, with an optional fix as a button. */
export function Banner({tone, icon, children, action, onDismiss}: {
    tone: BannerTone
    icon?: IconName
    children: ReactNode
    action?: {label: string; onClick: () => void}
    onDismiss?: () => void
}) {
    return (
        <div className={`banner ${tone}`} role={tone === 'error' ? 'alert' : 'status'}>
            <Icon name={icon ?? (tone === 'success' ? 'check' : tone === 'info' ? 'bell' : 'alert')} size={15}/>
            <div className="banner-text">{children}</div>
            {action && (
                <button type="button" className="button small" onClick={action.onClick}>
                    {action.label}
                </button>
            )}
            {onDismiss && (
                <button type="button" className="icon-button" aria-label="Dismiss" onClick={onDismiss}>
                    <Icon name="close" size={14}/>
                </button>
            )}
        </div>
    )
}

/** A dialog over the app. Escape or a click outside closes it. */
export function Modal({title, children, onClose, footer}: {title: string; children: ReactNode; onClose: () => void; footer?: ReactNode}) {
    useEffect(() => {
        const close = (event: KeyboardEvent) => {
            if (event.key === 'Escape') onClose()
        }
        document.addEventListener('keydown', close)
        return () => document.removeEventListener('keydown', close)
    }, [onClose])

    return (
        <div className="modal-backdrop" onMouseDown={event => event.target === event.currentTarget && onClose()}>
            <div className="modal" role="dialog" aria-modal="true" aria-label={title}>
                <header>
                    <h2>{title}</h2>
                    <button type="button" className="icon-button" aria-label="Close" onClick={onClose}>
                        <Icon name="close" size={15}/>
                    </button>
                </header>
                <div className="modal-body">{children}</div>
                {footer && <footer>{footer}</footer>}
            </div>
        </div>
    )
}

/** Asks before a change that takes something away, such as disabling a user, revoking access or discarding changes. */
export function ConfirmDialog({title, confirm, danger, busy, children, onConfirm, onClose}: {
    title: string
    confirm: string
    danger?: boolean
    busy?: boolean
    children: ReactNode
    onConfirm: () => void
    onClose: () => void
}) {
    return (
        <Modal title={title} onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="button" className={`button ${danger ? 'danger solid' : 'primary'}`} disabled={busy} onClick={onConfirm} autoFocus>{confirm}</button>
            </>
        }>
            <p>{children}</p>
        </Modal>
    )
}

export type MenuItem = {label: string; icon?: IconName; onClick: () => void; danger?: boolean; disabled?: boolean} | 'separator'

/** A right-click menu at the pointer. */
export function ContextMenu({x, y, items, onClose}: {x: number; y: number; items: MenuItem[]; onClose: () => void}) {
    const root = useRef<HTMLDivElement>(null)
    useEffect(() => {
        const close = (event: MouseEvent | KeyboardEvent) => {
            if (event instanceof KeyboardEvent ? event.key === 'Escape' : !root.current?.contains(event.target as Node)) onClose()
        }
        document.addEventListener('mousedown', close)
        document.addEventListener('keydown', close)
        window.addEventListener('blur', onClose)
        return () => {
            document.removeEventListener('mousedown', close)
            document.removeEventListener('keydown', close)
            window.removeEventListener('blur', onClose)
        }
    }, [onClose])

    // Keep the menu on screen.
    const left = Math.min(x, window.innerWidth - 220)
    const top = Math.min(y, window.innerHeight - items.length * 32 - 16)
    return (
        <div ref={root} className="context-menu" role="menu" style={{left, top}}>
            {items.map((item, index) => item === 'separator'
                ? <hr key={index}/>
                : (
                    <button
                        key={item.label}
                        type="button"
                        role="menuitem"
                        className={item.danger ? 'danger' : ''}
                        disabled={item.disabled}
                        onClick={() => {
                            onClose()
                            item.onClick()
                        }}
                    >
                        {item.icon && <Icon name={item.icon} size={14}/>}
                        {item.label}
                    </button>
                ))}
        </div>
    )
}

export type DetailTab = {id: string; label: string; content: ReactNode}

/**
 * Tabs across the top of a detail pane (Diff, Details, ...). The chosen tab stays chosen while the selection on the
 * left changes; every page opens on its first tab.
 */
export function DetailTabs({tabs, label}: {tabs: DetailTab[]; label: string}) {
    const [chosen, setChosen] = useState(tabs[0]?.id)
    const active = tabs.find(t => t.id === chosen) ?? tabs[0]
    return (
        <div className="detail-tabs">
            <div className="detail-tab-strip" role="tablist" aria-label={label}>
                {tabs.map(tab => (
                    <button key={tab.id} type="button" role="tab" aria-selected={tab.id === active?.id} className={tab.id === active?.id ? 'active' : ''}
                            onClick={() => setChosen(tab.id)}>
                        {tab.label}
                    </button>
                ))}
            </div>
            <div className="detail-tab-body" role="tabpanel">{active?.content}</div>
        </div>
    )
}

/** The Diff tab until diffs exist: names what would be compared and says it's coming. */
export function DiffPlaceholder({path, detail}: {path: string | undefined; detail?: string}) {
    return (
        <div className="diff-placeholder">
            {path && (
                <header>
                    <code>{path}</code>
                    {detail && <small>{detail}</small>}
                    <em className="preview-tag" title="Diffs aren't built yet.">Coming soon</em>
                </header>
            )}
            <EmptyState icon="code" title={path ? 'Diffs are coming soon' : 'Select a file to see its diff'}>
                {path ? 'Side-by-side diffs of text files, and previews of images and other assets, will show here.' : undefined}
            </EmptyState>
        </div>
    )
}
