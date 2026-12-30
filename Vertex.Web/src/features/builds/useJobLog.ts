import {useEffect, useState} from 'react'
import {type HostEvent, subscribeEvents} from '../../host/client'

export type LogLine = {t: number; k: 'out' | 'err' | 'vx'; m: string}

/** A stretch of a log: `lines[0]` is line `first` (from 0) of the run. */
export type JobLog = {run: string; first: number; lines: readonly LogLine[]}

/** An earlier part of a log to show instead of its end. */
export type LogPart = {run: string; from: number; to: number}

type LogEvent = {type: 'lines' | 'reconnecting' | 'end'; run: string | null; first: number; lines: LogLine[] | null; status: string | null; stored: boolean}

export type JobLogState = {
    log: JobLog | undefined
    /** Set once everything asked for is here: the job's status, and whether it has a log at all. */
    end: {status: string | null; stored: boolean} | undefined
    reconnecting: boolean
    startedOver: boolean
}

/** How much of a log is shown at a time. A log can hold millions of lines, more than a page can scroll through. */
export const LOG_PART_LINES = 100_000

/**
 * Follows a job's log: its last lines and then new ones as the job prints them, or with `part` just that part. For
 * another job or part, mount the component again (with a `key`).
 */
export function useJobLog(jobNumber: number, part: LogPart | undefined): JobLogState {
    const [state, setState] = useState<JobLogState>({log: undefined, end: undefined, reconnecting: false, startedOver: false})

    useEffect(() => {
        const controller = new AbortController()
        let run = part?.run ?? ''
        let next = part?.from ?? 0

        const onEvent = (event: HostEvent) => {
            const data = event.data as LogEvent
            if (data.type === 'reconnecting') {
                setState(previous => ({...previous, reconnecting: true}))
            } else if (data.type === 'end') {
                controller.abort()
                setState(previous => ({...previous, reconnecting: false, end: {status: data.status, stored: data.stored}}))
            } else if (data.type === 'lines' && data.run && data.lines) {
                const startedOver = run !== '' && data.run !== run
                run = data.run
                next = data.first + data.lines.length
                const done = part !== undefined && !startedOver && next >= part.to
                if (done) controller.abort()
                const added = {run: data.run, first: data.first, lines: done ? data.lines.slice(0, part.to - data.first) : data.lines}
                setState(previous => ({
                    log: append(previous.log, added),
                    end: done ? {status: null, stored: true} : undefined,
                    reconnecting: false,
                    startedOver: previous.startedOver || startedOver,
                }))
            }
        }

        // Asked again for every connection, so one that was lost goes on at the next line.
        const path = () => `/api/builds/jobs/${jobNumber}/log?run=${run}&from=${next}&tail=${LOG_PART_LINES}`
        subscribeEvents(path, onEvent, controller.signal, () => setState(previous => (previous.end ? previous : {...previous, reconnecting: true})))
        return () => controller.abort()
    }, [jobNumber, part])

    return state
}

function append(log: JobLog | undefined, added: JobLog): JobLog {
    if (!log || log.run !== added.run) return added
    const lines = log.lines.concat(added.lines)
    // A job that prints for hours keeps only the end here; the rest is an "earlier lines" click away.
    if (lines.length <= 2 * LOG_PART_LINES) return {...log, lines}
    const drop = lines.length - LOG_PART_LINES
    return {run: log.run, first: log.first + drop, lines: lines.slice(drop)}
}
