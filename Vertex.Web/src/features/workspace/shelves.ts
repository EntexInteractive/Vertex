import {useCallback, useEffect, useState} from 'react'
import {useWorkspace} from '../../app/workspace'
import {call, host, HostError, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'

export type Shelf = HostSchemas['ShelfDto']
export type ShelfDetails = HostSchemas['ShelfDetailsDto']

/**
 * The open workspace's project's shelves, newest first: the user's own, or everyone's with `all`. They live on the
 * server, so the list is read again after each operation (a shelve or unshelve finishing) and on `reload`.
 */
export function useShelves(all: boolean): {shelves: Shelf[] | undefined; error: string | undefined; loading: boolean; reload: () => void} {
    const {current, result} = useWorkspace()
    const [shelves, setShelves] = useState<Shelf[]>()
    const [error, setError] = useState<string>()
    const [generation, setGeneration] = useState(0)
    // What the shown list was read for: while it differs from what's asked, a read is under way.
    const [loaded, setLoaded] = useState<{all: boolean; generation: number}>()
    const reload = useCallback(() => setGeneration(g => g + 1), [])

    useEffect(() => {
        if (!current) return
        const controller = new AbortController()
        call(host.GET('/api/workspaces/current/shelves', {params: {query: {all}}, signal: controller.signal})).then(
            list => {
                setShelves(list)
                setError(undefined)
                setLoaded({all, generation})
            },
            (e: unknown) => {
                if (controller.signal.aborted) return
                setError(e instanceof HostError ? e.message : String(e))
                setLoaded({all, generation})
            },
        )
        return () => controller.abort()
    }, [current, result, all, generation])

    const loading = !!current && (loaded?.all !== all || loaded.generation !== generation)
    return {shelves: current ? shelves : undefined, error, loading, reload}
}

/** One shelf's files, or undefined while they load. */
export function useShelf(number: number | undefined): {details: ShelfDetails | undefined; error: string | undefined} {
    const {data, error} = useHostQuery(
        signal => number === undefined
            ? Promise.resolve(undefined)
            : call(host.GET('/api/workspaces/current/shelves/{number}', {params: {path: {number}}, signal})),
        [number],
    )
    // A newer selection keeps showing the previous shelf until its own files arrive; hide those.
    return {details: data?.shelf.number === number ? data : undefined, error: error?.message}
}
