import {type FormEvent, useState} from 'react'
import {Icon} from '../../components/Icon'
import {Banner, Modal} from '../../components/ui'
import {call, host, type HostSchemas} from '../../host/client'
import {formatRevision, plural} from '../../lib/format'
import {errorText} from '../users/errorText'
import type {MergeState} from './graphLayout'

type MergeChoice = HostSchemas['MergeChoice']
type MergeResult = HostSchemas['MergeResultDto']

/** One side of a merge: a branch, in this project or (for an upstream) another one. */
export type MergeEnd = {id: string; name: string; projectId: string}

export type MergePlan = {
    source: MergeEnd
    target: MergeEnd
    /** Revisions waiting to go this way, when known. */
    pending?: number
    state: MergeState
    /** True when it runs by itself after every revision (a merge target). */
    auto?: boolean
}

const CONFLICTS_SHOWN = 200

/**
 * Reviews and runs a merge into a branch, from the branch's details (Merge incoming changes). With several branches
 * waiting to come in, it starts with the one with most waiting and lets you pick another. Each merge is like
 * `vx merge <source> --into <target>`: what waits to go across and whether it would
 * conflict, an optional description, and for conflicts which side wins (`--keep-target` / `--take-source`). A merge
 * refused by conflicts lists them and offers the choice, so nothing is written until someone decides. Afterwards it
 * shows the revision it wrote and how the target's own merge chain carried on.
 */
export function MergeDialog({plans, onClose, onMerged}: {plans: MergePlan[]; onClose: () => void; onMerged: () => void}) {
    const choices = [...plans].sort((a, b) => (b.pending ?? 0) - (a.pending ?? 0))
    const [index, setIndex] = useState(0)
    const plan = choices[Math.min(index, choices.length - 1)]
    const {source, target} = plan
    const [message, setMessage] = useState('')
    const [resolve, setResolve] = useState<MergeChoice>('None')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const [result, setResult] = useState<MergeResult>()

    const conflicts = result && result.revision == null && result.conflictsTotal > 0
    const offerChoice = plan.state === 'Conflicts' || conflicts
    const done = result !== undefined && !conflicts

    const choose = (next: number) => {
        setIndex(next)
        setResult(undefined)
        setResolve('None')
        setError(undefined)
    }

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (done) {
            onClose()
            return
        }
        setBusy(true)
        setError(undefined)
        try {
            const merged = await call(host.POST('/api/projects/{projectId}/merges', {
                params: {path: {projectId: target.projectId}},
                body: {
                    sourceBranchId: source.id,
                    targetBranchId: target.id,
                    sourceProjectId: source.projectId === target.projectId ? null : source.projectId,
                    message: message.trim() || null,
                    resolve,
                },
            }))
            setResult(merged)
            if (merged.revision != null || merged.conflictsTotal === 0) onMerged()
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
        }
    }

    return (
        <Modal title={done ? 'Merged' : `Merge ${source.name} into ${target.name}`} onClose={onClose} footer={
            <>
                {!done && <button type="button" className="button" onClick={onClose}>Cancel</button>}
                <button type="submit" form="merge-form" className={`button primary ${resolve !== 'None' && !done ? 'danger' : ''}`} disabled={busy}>
                    <Icon name={done ? 'check' : 'branch'} size={14}/>
                    {done ? 'Done' : busy ? 'Merging…' : resolve === 'None' ? 'Merge' : 'Merge and settle conflicts'}
                </button>
            </>
        }>
            <form id="merge-form" className="merge-form" onSubmit={submit}>
                {done ? (
                    <MergeOutcome result={result} source={source.name} target={target.name}/>
                ) : (
                    <>
                        {choices.length > 1 && (
                            <label className="field merge-source">
                                <span>Merge from <span className="muted">({choices.length} branches have changes for {target.name})</span></span>
                                <select value={index} onChange={e => choose(Number(e.target.value))}>
                                    {choices.map((choice, i) => (
                                        <option key={`${choice.source.projectId}:${choice.source.id}`} value={i}>
                                            {choice.source.name}{choice.pending ? ` · ${plural(choice.pending, 'change')} waiting` : ''}{choice.state === 'Conflicts' ? ' · conflicts' : ''}
                                        </option>
                                    ))}
                                </select>
                            </label>
                        )}
                        <div className="merge-route">
                            <span className="merge-end"><Icon name={source.projectId === target.projectId ? 'branch' : 'cloud'} size={13}/>{source.name}</span>
                            <Icon name="chevron" size={14}/>
                            <span className="merge-end"><Icon name="branch" size={13}/>{target.name}</span>
                        </div>
                        <p className="muted">{describe(plan)}</p>
                        {plan.auto && (
                            <p className="muted">This merge also runs by itself after every revision on {source.name}; merging now catches up a chain that stopped.</p>
                        )}

                        {conflicts && (
                            <Banner tone="error">
                                {plural(result.conflictsTotal, 'file')} changed on both branches, so nothing was merged. Pick which side wins below, or
                                merge them by hand in a workspace.
                            </Banner>
                        )}
                        {conflicts && (
                            <ul className="conflict-list">
                                {result.conflicts.slice(0, CONFLICTS_SHOWN).map(path => <li key={path}><code>{path}</code></li>)}
                                {result.conflictsTotal > Math.min(result.conflicts.length, CONFLICTS_SHOWN) && (
                                    <li className="muted">and {result.conflictsTotal - Math.min(result.conflicts.length, CONFLICTS_SHOWN)} more</li>
                                )}
                            </ul>
                        )}

                        {offerChoice && (
                            <fieldset className="merge-choice">
                                <legend>Files changed on both branches</legend>
                                <label>
                                    <input type="radio" name="resolve" checked={resolve === 'None'} onChange={() => setResolve('None')}/>
                                    <span><b>Stop and list them</b><small>Nothing is written while any file conflicts.</small></span>
                                </label>
                                <label>
                                    <input type="radio" name="resolve" checked={resolve === 'KeepTarget'} onChange={() => setResolve('KeepTarget')}/>
                                    <span><b>Keep {target.name}'s version</b><small>Like <code>--keep-target</code>: the rest of {source.name}'s changes still come across.</small></span>
                                </label>
                                <label>
                                    <input type="radio" name="resolve" checked={resolve === 'TakeSource'} onChange={() => setResolve('TakeSource')}/>
                                    <span><b>Take {source.name}'s version</b><small>Like <code>--take-source</code>: {target.name}'s edits to those files are replaced.</small></span>
                                </label>
                            </fieldset>
                        )}

                        <label className="field">
                            <span>Description <span className="muted">(optional)</span></span>
                            <input value={message} onChange={e => setMessage(e.target.value)} placeholder={`Merge ${source.name} into ${target.name}`}/>
                        </label>
                        <p className="muted">Merging writes one revision on {target.name} on the server; nobody's workspace changes until they sync.</p>
                        {error && <Banner tone="error">{error}</Banner>}
                    </>
                )}
            </form>
        </Modal>
    )
}

function describe(plan: MergePlan): string {
    const waiting = plan.pending ? plural(plan.pending, 'change') : 'Changes'
    switch (plan.state) {
        case 'Ready':
            return `${waiting} waiting, and they merge cleanly.`
        case 'Conflicts':
            return `${waiting} waiting, but some files changed on both branches: choose which side wins, or the merge stops.`
        case 'UpToDate':
            return plan.pending
                ? `${waiting} not merged yet, but ${plan.target.name} already has the same files; merging only records it.`
                : `${plan.target.name} already has everything from ${plan.source.name}; merging does nothing.`
        case 'Behind':
            return `Take in ${plan.target.name}'s latest revisions on ${plan.source.name} first; until then the server refuses this merge.`
        default:
            return plan.pending ? `${waiting} waiting; not checked for conflicts yet.` : 'Not checked yet: merging tells you what happens.'
    }
}

function MergeOutcome({result, source, target}: {result: MergeResult; source: string; target: string}) {
    return (
        <div className="merge-outcome">
            {result.revision != null ? (
                <p>
                    <Icon name="check" size={14}/> Merged {source} into {target} as <b>{formatRevision(result.revision)}</b>: {plural(result.files, 'file')} changed
                    {result.resolved > 0 && <>, {plural(result.resolved, 'conflict')} settled</>}.
                </p>
            ) : (
                <p><Icon name="check" size={14}/> {target} already had everything from {source}. Nothing to merge.</p>
            )}
            {result.autoMerges.length > 0 && (
                <>
                    <h3 className="section-title">Automatic merges it set off</h3>
                    <ul className="flow-list">
                        {result.autoMerges.map((m, i) => (
                            <li key={i}>
                                <span className={`edge-pill ${m.error || m.conflicts > 0 ? 'conflicts' : 'ready'}`}>{m.revision != null ? formatRevision(m.revision) : m.error || m.conflicts > 0 ? '!' : '='}</span>
                                <span>
                                    {m.source} → {m.target}
                                    <span className="muted">
                                        {m.revision != null ? ` · ${plural(m.files, 'file')}` : ''}
                                        {m.conflicts > 0 ? ` · stopped: ${plural(m.conflicts, 'conflict')}; merge it here to settle them` : ''}
                                        {m.error ? ` · stopped: ${m.error}` : ''}
                                        {m.revision == null && !m.error && m.conflicts === 0 ? ' · already up to date' : ''}
                                    </span>
                                </span>
                            </li>
                        ))}
                    </ul>
                </>
            )}
        </div>
    )
}
