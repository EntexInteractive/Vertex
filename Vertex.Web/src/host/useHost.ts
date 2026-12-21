import {type DependencyList, useEffect, useRef, useState} from 'react'
import {HostError, type HostEvent, subscribeEvents, subscribeHostEvents} from './client'

export type HostQuery<T> = {data: T | undefined; error: HostError | undefined; loading: boolean}

/**
 * Runs a host call when the component mounts or `deps` change, and aborts it on unmount. `loading` is true until the
 * first result; later runs keep showing the previous data until theirs arrives. Works in both hosts; workspace calls
 * belong behind `hasDesktopHost()`.
 *
 *     const session = useHostQuery(signal => call(host.GET('/api/session', {signal})), [])
 */
export function useHostQuery<T>(query: (signal: AbortSignal) => Promise<T>, deps: DependencyList): HostQuery<T> {
    const [state, setState] = useState<HostQuery<T>>({data: undefined, error: undefined, loading: true})

    useEffect(() => {
        const controller = new AbortController()
        query(controller.signal).then(
            data => setState({data, error: undefined, loading: false}),
            (error: unknown) => {
                if (controller.signal.aborted) return
                const hostError = error instanceof HostError ? error : new HostError(String(error), 0)
                setState(previous => ({data: previous.data, error: hostError, loading: false}))
            },
        )
        return () => controller.abort()
        // The caller owns the dependency list, like useEffect.
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, deps)

    return state
}

/** Calls `onEvent` for host events while the component is mounted. Only the desktop app sends any. */
export function useHostEvents(onEvent: (event: HostEvent) => void): void {
    useSubscription(onEvent, subscribeHostEvents)
}

/**
 * Calls `onEvent` for the events of a Server-Sent Events route both hosts answer (e.g. `/api/agents/events`) while
 * the component is mounted, in the desktop app and the browser. A null path subscribes to nothing.
 */
export function useEventStream(path: string | null, onEvent: (event: HostEvent) => void): void {
    useSubscription(onEvent, (handler, signal) => {
        if (path !== null) subscribeEvents(path, handler, signal)
    }, path ?? '')
}

function useSubscription(onEvent: (event: HostEvent) => void, subscribe: (handler: (event: HostEvent) => void, signal: AbortSignal) => void, key = '') {
    // Subscribe once and call the latest handler, so a new handler every render doesn't reconnect the stream.
    const handler = useRef(onEvent)
    useEffect(() => {
        handler.current = onEvent
    })

    useEffect(() => {
        const controller = new AbortController()
        subscribe(event => handler.current(event), controller.signal)
        return () => controller.abort()
        // Only reconnect when the route changes.
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [key])
}
