import {useEffect, useState} from 'react'
import {useWorkspace} from '../../app/workspace'
import {call, host, HostError, type HostSchemas} from '../../host/client'

export type Stash = HostSchemas['StashDto']
export type StashEntry = HostSchemas['StashEntryDto']

/**
 * The open workspace's local stashes, newest first. Reloaded with every new status, which follows each operation and
 * each drop, so the list never needs polling.
 */
export function useStashes(): {stashes: Stash[] | undefined; error: string | undefined} {
    const {current, status} = useWorkspace()
    const [stashes, setStashes] = useState<Stash[]>()
    const [error, setError] = useState<string>()

    useEffect(() => {
        if (!current) return
        const controller = new AbortController()
        call(host.GET('/api/workspaces/current/stashes', {signal: controller.signal})).then(
            list => {
                setStashes(list)
                setError(undefined)
            },
            (e: unknown) => {
                if (!controller.signal.aborted) setError(e instanceof HostError ? e.message : String(e))
            },
        )
        return () => controller.abort()
    }, [current, status])

    return {stashes: current ? stashes : undefined, error}
}
