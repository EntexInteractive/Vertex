import {type KeyboardEvent, useEffect, useRef, useState} from 'react'
import {useNavigate, useParams} from 'react-router'
import {useSession} from '../../app/session'
import {useShownBranch} from '../../app/workspace'
import {EmptyState} from '../../components/EmptyState'
import {SplitPane} from '../../components/SplitPane'
import {Banner, PaneHeader, RefreshButton} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useEventStream, useHostQuery} from '../../host/useHost'
import {formatDateTime, formatRelativeTime, formatRevision} from '../../lib/format'
import {JobLogView} from './JobLogView'
import {formatTook, isRunning, jobName, mainJob, statusText} from './status'

type Build = HostSchemas['VBuild']
type Job = HostSchemas['VJob']

const ROW_HEIGHT = 48

/** A build with many jobs sends a burst of events: one reload covers it. */
const RELOAD_DELAY_MS = 250

/**
 * The Builds section: the latest builds of the top bar's branch, and for the selected one its jobs and what each of
 * them prints, live. The address names the build and the job (`#/builds/12/34`), so it can be shared; `vx build` prints
 * it.
 */
export function BuildsPage() {
    const {project} = useSession()
    const branch = useShownBranch()
    const navigate = useNavigate()
    const params = useParams()
    const [reload, setReload] = useState(0)

    const builds = useHostQuery(
        signal => project && branch
            ? call(host.GET('/api/projects/{projectId}/builds', {params: {path: {projectId: project.id}, query: {branchId: branch.id}}, signal}))
            : Promise.resolve([] as Build[]),
        [project?.id, branch?.id, reload],
    )

    const reloadTimer = useRef<number>(undefined)
    useEffect(() => () => window.clearTimeout(reloadTimer.current), [])
    useEventStream(project && branch ? `/api/projects/${project.id}/builds/events?branchId=${branch.id}` : null, () => {
        window.clearTimeout(reloadTimer.current)
        reloadTimer.current = window.setTimeout(() => setReload(n => n + 1), RELOAD_DELAY_MS)
    })

    // Picking another branch in the top bar leaves the build of the last one.
    const shownBranch = useRef(branch?.id)
    useEffect(() => {
        if (shownBranch.current !== undefined && branch?.id !== undefined && shownBranch.current !== branch.id) navigate('/builds', {replace: true})
        shownBranch.current = branch?.id ?? shownBranch.current
    }, [branch?.id, navigate])

    const list = builds.data ?? []
    const asked = Number(params.number)
    const selected = asked > 0 ? asked : list.find(b => b.branchId === branch?.id)?.number
    const activeIndex = list.findIndex(b => b.number === selected)

    const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
        if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return
        event.preventDefault()
        const next = list[activeIndex + (event.key === 'ArrowDown' ? 1 : -1)]
        if (next) navigate(`/builds/${next.number}`)
    }

    return (
        <SplitPane id="builds" initial={400} list={
            <div className="builds-pane">
                <PaneHeader title={branch ? `Builds of ${branch.name}` : 'Builds'} count={builds.data?.length}>
                    <RefreshButton loading={builds.loading} disabled={!branch} onClick={() => setReload(n => n + 1)}/>
                </PaneHeader>
                {builds.error && <Banner tone="error">{builds.error.message}</Banner>}
                <div className="changes-list">
                    {!branch ? (
                        <EmptyState icon="branch" title="No branch">Pick a project to see its builds.</EmptyState>
                    ) : builds.loading && !builds.data ? (
                        <EmptyState icon="clock" title="Loading builds…"/>
                    ) : list.length === 0 ? (
                        <EmptyState icon="build" title="No builds yet">
                            Builds are defined in .vertex/builds/ and start on a submit or with vx build run.
                        </EmptyState>
                    ) : (
                        <VirtualList items={list} rowHeight={ROW_HEIGHT} label="Builds" activeIndex={activeIndex} onKeyDown={onKeyDown} render={(build, index) => (
                            <BuildRow build={build} active={index === activeIndex} onSelect={() => navigate(`/builds/${build.number}`)}/>
                        )}/>
                    )}
                </div>
            </div>
        } detail={selected
            ? <BuildDetail key={selected} number={selected} job={Number(params.job) || undefined} reload={reload}/>
            : <EmptyState icon="build" title="Select a build"/>}/>
    )
}

function BuildRow({build, active, onSelect}: {build: Build; active: boolean; onSelect: () => void}) {
    return (
        <div className={`build-row ${active ? 'active' : ''}`} onClick={onSelect} role="option" aria-selected={active}>
            <StatusDot status={build.status}/>
            <span className="build-row-main">
                <span><code>#{build.number}</code> {build.name}</span>
                <small>{formatRevision(build.revision)} · {build.trigger === 'submit' ? 'submitted by' : 'started by'} {build.requestedBy}</small>
            </span>
            <span className="build-row-side">
                <span className={`build-status ${build.status}`}>{statusText(build.status)}</span>
                <time title={formatDateTime(build.createdAt)}>{formatRelativeTime(build.createdAt)}</time>
            </span>
        </div>
    )
}

function BuildDetail({number, job, reload}: {number: number; job: number | undefined; reload: number}) {
    const navigate = useNavigate()
    const query = useHostQuery(signal => call(host.GET('/api/builds/{number}', {params: {path: {number}}, signal})), [number, reload])
    const build = query.data
    const shown = build?.jobs?.find(j => j.number === job)
    const now = useNow(build !== undefined && build.finishedAt === null)

    // Settle on a job once, in the address: the log being read shouldn't change when another job starts or fails.
    const first = build && !shown ? mainJob(build)?.number : undefined
    useEffect(() => {
        if (first !== undefined) navigate(`/builds/${number}/${first}`, {replace: true})
    }, [first, number, navigate])

    if (!build) return query.error ? <EmptyState icon="alert" title="Can't show this build">{query.error.message}</EmptyState> : <EmptyState icon="clock" title="Loading the build…"/>

    const options = Object.entries(build.options)
    return (
        <div className="build-detail">
            <header className="build-header">
                <h2>
                    <StatusDot status={build.status}/>
                    <code>#{build.number}</code> {build.name}
                    <span className={`build-status ${build.status}`}>{statusText(build.status)}</span>
                </h2>
                <p className="muted">
                    {build.branch} at {formatRevision(build.revision)} · {build.trigger === 'submit' ? 'submitted by' : 'started by'} {build.requestedBy}{' '}
                    <time title={formatDateTime(build.createdAt)}>{formatRelativeTime(build.createdAt, now)}</time> · {build.finishedAt === null ? 'running for' : 'took'}{' '}
                    {formatTook((build.finishedAt ?? now) - build.createdAt)}
                    {options.length > 0 && ` · ${options.map(([name, value]) => `${name}=${value}`).join(', ')}`}
                </p>
                {build.message && <p>{build.message}</p>}
            </header>
            {query.error && <Banner tone="error">{query.error.message}</Banner>}
            <div className="build-jobs" role="listbox" aria-label="Jobs">
                {(build.jobs ?? []).map(j => (
                    <button key={j.id} type="button" role="option" aria-selected={j === shown} className={`build-job ${j === shown ? 'active' : ''}`}
                            onClick={() => navigate(`/builds/${number}/${j.number}`, {replace: true})}>
                        <StatusDot status={j.status}/>
                        <span className="build-job-name">{jobName(j)}</span>
                        <span className="muted">{j.agent ?? ''}</span>
                        <span className={`build-status ${j.status}`}>{statusText(j.status)}</span>
                        <span className="muted build-job-time">{jobTime(j, now)}</span>
                    </button>
                ))}
            </div>
            {shown?.status === 'failed' && shown.message && <Banner tone="error">{shown.message.split('\n')[0]}</Banner>}
            {shown && <JobLogView key={shown.number} job={shown}/>}
        </div>
    )
}

function jobTime(job: Job, now: number): string {
    return job.startedAt === null ? '' : formatTook((job.finishedAt ?? now) - job.startedAt)
}

function StatusDot({status}: {status: string}) {
    return <i className={`build-dot ${isRunning(status) ? 'running' : status}`} aria-hidden="true"/>
}

/** The time, ticking every second while `ticking`. */
function useNow(ticking: boolean): number {
    const [now, setNow] = useState(() => Date.now())
    useEffect(() => {
        if (!ticking) return
        const timer = window.setInterval(() => setNow(Date.now()), 1000)
        return () => window.clearInterval(timer)
    }, [ticking])
    return now
}
