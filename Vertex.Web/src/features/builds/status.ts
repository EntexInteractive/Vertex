import type {HostSchemas} from '../../host/client'

type Job = HostSchemas['VJob']
type Build = HostSchemas['VBuild']

const TEXT: Record<string, string> = {
    waiting: 'Waiting', queued: 'Queued', assigned: 'Starting', running: 'Running', succeeded: 'Succeeded', failed: 'Failed', skipped: 'Skipped', cancelled: 'Cancelled',
}

/** The word for a build's or job's status. */
export function statusText(status: string): string {
    return TEXT[status] ?? status
}

export function isRunning(status: string): boolean {
    return status === 'running' || status === 'assigned'
}

/** Its name in the build: "cook (Win64)". */
export function jobName(job: Job): string {
    return job.name ?? `Job #${job.number}`
}

/** The job whose log to open first: the one that failed, else the one running, else the first. */
export function mainJob(build: Build): Job | undefined {
    const jobs = build.jobs ?? []
    return jobs.find(j => j.status === 'failed') ?? jobs.find(j => isRunning(j.status)) ?? jobs[0]
}

/** "45s", "3m 12s", "1h 4m". */
export function formatTook(milliseconds: number): string {
    const seconds = Math.max(0, Math.round(milliseconds / 1000))
    if (seconds < 60) return `${seconds}s`
    const minutes = Math.floor(seconds / 60)
    return minutes < 60 ? `${minutes}m ${seconds % 60}s` : `${Math.floor(minutes / 60)}h ${minutes % 60}m`
}
