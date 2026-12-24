import {type ReactNode, useLayoutEffect, useMemo, useRef, useState} from 'react'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner} from '../../components/ui'
import type {HostSchemas} from '../../host/client'
import {formatDateTime, plural} from '../../lib/format'
import {parseAnsi, plainText} from './ansi'
import {jobName} from './status'
import {type JobLog, LOG_PART_LINES, type LogLine, type LogPart, useJobLog} from './useJobLog'

type Job = HostSchemas['VJob']

const ROW_HEIGHT = 18
const OVERSCAN = 20

/** What a job printed, live while it runs. Shows the end of the log; earlier parts are a click away. */
export function JobLogView({job}: {job: Job}) {
    const [part, setPart] = useState<LogPart>()
    return <LogPartView key={part ? `${part.run}:${part.from}` : 'end'} job={job} part={part} onPart={setPart}/>
}

function LogPartView({job, part, onPart}: {job: Job; part: LogPart | undefined; onPart: (part: LogPart | undefined) => void}) {
    const {log, end, reconnecting, startedOver} = useJobLog(job.number, part)
    const [copied, setCopied] = useState(false)
    const live = part === undefined && end === undefined

    const showEarlier = () => {
        if (log) onPart({run: log.run, from: Math.max(0, log.first - LOG_PART_LINES), to: log.first})
    }
    const copy = () => {
        if (!log) return
        void navigator.clipboard?.writeText(log.lines.map(line => plainText(line.m)).join('\n')).then(() => {
            setCopied(true)
            window.setTimeout(() => setCopied(false), 1500)
        })
    }

    return (
        <section className="job-log" aria-label={`Log of ${jobName(job)}`}>
            <header className="job-log-header">
                <b>{jobName(job)}</b>
                {live && log && <span className="job-log-live"><i/>Live</span>}
                <span className="muted">
                    {log && (log.first > 0 || part
                        ? `Lines ${(log.first + 1).toLocaleString()}–${(log.first + log.lines.length).toLocaleString()}`
                        : plural(log.lines.length, 'line'))}
                </span>
                <span className="job-log-actions">
                    {log && log.first > 0 && <button type="button" className="link-button" onClick={showEarlier}>Earlier lines</button>}
                    {part && <button type="button" className="link-button" onClick={() => onPart(undefined)}>Latest lines</button>}
                    <button type="button" className="icon-button" onClick={copy} disabled={!log} title={copied ? 'Copied' : 'Copy the lines shown'} aria-label="Copy the lines shown">
                        <Icon name={copied ? 'check' : 'copy'} size={14}/>
                    </button>
                </span>
            </header>
            {reconnecting && <Banner tone="warning">Lost the connection to the server. Trying again…</Banner>}
            {startedOver && <Banner tone="info">The job started over because its agent went away. This is its new try.</Banner>}
            {log ? <LogLines log={log}/> : <NoLines job={job} stored={end?.stored} ended={end !== undefined}/>}
        </section>
    )
}

function NoLines({job, stored, ended}: {job: Job; stored: boolean | undefined; ended: boolean}) {
    if (job.status === 'waiting') return <EmptyState icon="clock" title="Waiting for the jobs it needs"/>
    if (job.status === 'queued') return <EmptyState icon="clock" title="Waiting for an agent">{job.message}</EmptyState>
    if (job.status === 'skipped') return <EmptyState icon="minus" title="This job was skipped">{job.message}</EmptyState>
    if (!ended) return <EmptyState icon="clock" title="Loading the log…"/>
    if (job.startedAt === null) return <EmptyState icon="minus" title="This job never started">{job.message}</EmptyState>
    return (
        <EmptyState icon="file" title="No log">
            {stored ? 'The job printed nothing.' : 'It was deleted because it got too old, or the agent never sent one.'}
        </EmptyState>
    )
}

/** The lines themselves. Only those in view are rendered, and the view sticks to the end until you scroll up. */
function LogLines({log}: {log: JobLog}) {
    const root = useRef<HTMLDivElement>(null)
    const stick = useRef(true)
    const [atEnd, setAtEnd] = useState(true)
    const [scrollTop, setScrollTop] = useState(0)
    const [height, setHeight] = useState(600)

    const scrollToEnd = () => {
        const element = root.current
        if (!element) return
        stick.current = true
        element.scrollTop = element.scrollHeight
    }

    useLayoutEffect(() => {
        const element = root.current
        if (!element) return
        const measure = () => {
            setHeight(element.clientHeight)
            if (stick.current) element.scrollTop = element.scrollHeight
        }
        const observer = new ResizeObserver(measure)
        observer.observe(element)
        measure()
        return () => observer.disconnect()
    }, [])

    // New lines keep the end in view. When old ones were dropped from the top, stay on the lines being read.
    const first = useRef(log.first)
    useLayoutEffect(() => {
        const element = root.current
        if (!element) return
        if (stick.current) element.scrollTop = element.scrollHeight
        else if (log.first > first.current) element.scrollTop -= (log.first - first.current) * ROW_HEIGHT
        first.current = log.first
    }, [log])

    const longest = useMemo(() => log.lines.reduce((most, line) => Math.max(most, line.m.length), 0), [log.lines])
    const digits = Math.max(4, String(log.first + log.lines.length).length)
    const start = Math.max(0, Math.floor(scrollTop / ROW_HEIGHT) - OVERSCAN)
    const stop = Math.min(log.lines.length, Math.ceil((scrollTop + height) / ROW_HEIGHT) + OVERSCAN)
    const rows: ReactNode[] = []
    for (let index = start; index < stop; index++) {
        const number = log.first + index
        rows.push(<Row key={number} line={log.lines[index]} number={number + 1} digits={digits} top={index * ROW_HEIGHT}/>)
    }

    return (
        <div className="job-log-body">
            <div ref={root} className="job-log-scroll" tabIndex={0} role="log" aria-live="off" onScroll={event => {
                const element = event.currentTarget
                stick.current = element.scrollHeight - element.scrollTop - element.clientHeight < ROW_HEIGHT
                setAtEnd(stick.current)
                setScrollTop(element.scrollTop)
            }}>
                <div className="job-log-lines" style={{height: log.lines.length * ROW_HEIGHT, minWidth: `calc(${longest + digits}ch + 48px)`}}>{rows}</div>
            </div>
            {!atEnd && (
                <button type="button" className="button small job-log-end" onClick={scrollToEnd}>
                    <Icon name="down" size={13}/>
                    Jump to the end
                </button>
            )}
        </div>
    )
}

function Row({line, number, digits, top}: {line: LogLine; number: number; digits: number; top: number}) {
    return (
        <div className={`job-log-line ${line.k}`} style={{top, height: ROW_HEIGHT}}>
            <span className="job-log-number" style={{width: `calc(${digits}ch + 12px)`}} title={formatDateTime(line.t)}>{number}</span>
            <span>
                {parseAnsi(line.m).map((piece, i) => (piece.className || piece.color
                    ? <span key={i} className={piece.className} style={piece.color ? {color: piece.color} : undefined}>{piece.text}</span>
                    : piece.text))}
            </span>
        </div>
    )
}
