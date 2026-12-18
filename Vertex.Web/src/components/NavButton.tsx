import type {ReactNode} from 'react'
import {NavLink, useMatch, useNavigate, useResolvedPath} from 'react-router'
import {hasDesktopHost} from '../host/client'

type NavButtonProps = {
    to: string
    className?: string | ((state: {isActive: boolean}) => string)
    children: ReactNode
    title?: string
    'aria-label'?: string
    'data-tip'?: string
}

/**
 * Navigation that looks and behaves like a NavLink. In the desktop app it's a button, because the embedded browser
 * shows a link's address in a bubble at the bottom left whenever a real link is hovered (WebView2's status bar, which
 * Photino can't turn off). In the browser it stays a link, so middle-click and "copy link" keep working.
 */
export function NavButton({to, className, children, ...rest}: NavButtonProps) {
    const navigate = useNavigate()
    const resolved = useResolvedPath(to)
    const isActive = useMatch({path: resolved.pathname, end: false}) !== null

    if (!hasDesktopHost()) return <NavLink to={to} className={className} {...rest}>{children}</NavLink>

    const classes = typeof className === 'function' ? className({isActive}) : `${className ?? ''} ${isActive ? 'active' : ''}`
    return (
        <button type="button" className={classes.trim()} aria-current={isActive ? 'page' : undefined} onClick={() => navigate(to)} {...rest}>
            {children}
        </button>
    )
}
