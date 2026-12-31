import {type FormEvent, useState} from 'react'
import {useSession} from '../../app/session'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, Modal} from '../../components/ui'
import {call, host} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {errorText} from '../users/errorText'
import type {BranchNode, UpstreamLink} from './graphLayout'

/** "Engine, Templates/" → ["Engine", "Templates/"]; the server tidies the slashes. */
function splitPaths(text: string): string[] {
    return text.split(/[,\n]/).map(path => path.trim()).filter(path => path.length > 0)
}

/**
 * Links a branch to an upstream (a branch of another project it takes its files from), changes the link or removes it,
 * like `vx upstream set` and `vx upstream clear`. Only the link changes: the upstream's files come in with the next
 * merge, which the branch's details offer once it's linked.
 */
export function UpstreamDialog({projectId, branch, link, onClose, onChanged}: {
    projectId: string
    branch: BranchNode
    link: UpstreamLink | undefined
    onClose: () => void
    onChanged: () => void
}) {
    const {projects} = useSession()
    // The current upstream stays in the lists even when this user can't see its project.
    const choices = projects.filter(p => p.id !== projectId)
    if (link && !choices.some(p => p.id === link.upstreamProjectId)) choices.unshift({id: link.upstreamProjectId, name: link.upstreamProject})

    const linkedPaths = link?.paths?.join(', ') ?? ''
    const [upstreamProject, setUpstreamProject] = useState(link?.upstreamProjectId ?? '')
    const [picked, setPicked] = useState(link?.upstreamBranchId)
    const [listed, setListed] = useState(linkedPaths.length > 0)
    const [paths, setPaths] = useState(linkedPaths)
    const [readOnly, setReadOnly] = useState(link?.readOnly ?? false)
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()
    const [unlinking, setUnlinking] = useState(false)

    const loaded = useHostQuery(
        async signal => upstreamProject
            ? {projectId: upstreamProject, list: await call(host.GET('/api/projects/{projectId}/branches', {params: {path: {projectId: upstreamProject}}, signal}))}
            : undefined,
        [upstreamProject],
    )
    // Until the picked project's own branches arrive, the query still holds the previous project's.
    const current = loaded.data?.projectId === upstreamProject ? loaded.data.list : undefined
    const branches = (current ?? []).map(b => ({id: b.id, name: b.name}))
    if (link && upstreamProject === link.upstreamProjectId && !branches.some(b => b.id === link.upstreamBranchId))
        branches.unshift({id: link.upstreamBranchId, name: link.upstreamBranch})
    const upstream = branches.find(b => b.id === picked) ?? branches.find(b => b.name.toLowerCase() === 'main') ?? branches[0]

    const project = choices.find(p => p.id === upstreamProject)
    const owned = splitPaths(paths)
    const ready = project !== undefined && upstream !== undefined && (!listed || owned.length > 0) && !busy

    const pickProject = (id: string) => {
        setUpstreamProject(id)
        setError(undefined)
        // The folders one project owns mean nothing in another.
        const back = id === link?.upstreamProjectId
        setPicked(back ? link?.upstreamBranchId : undefined)
        setListed(back && linkedPaths.length > 0)
        setPaths(back ? linkedPaths : '')
    }

    const run = async (change: () => Promise<unknown>) => {
        setBusy(true)
        setError(undefined)
        try {
            await change()
            onChanged()
            onClose()
        } catch (e) {
            setError(errorText(e))
            setUnlinking(false)
            setBusy(false)
        }
    }

    const target = {params: {path: {projectId, branchId: branch.id}}}
    const submit = (event: FormEvent) => {
        event.preventDefault()
        if (!ready) return
        void run(() => call(host.PUT('/api/projects/{projectId}/branches/{branchId}/upstream', {
            ...target,
            body: {project: project.name, branch: upstream.name, paths: listed ? owned : [], readOnly},
        })))
    }

    if (unlinking && link) {
        return (
            <ConfirmDialog title={`Unlink ${link.upstreamProject}/${link.upstreamBranch}`} confirm="Unlink" danger busy={busy} onClose={() => setUnlinking(false)}
                           onConfirm={() => void run(() => call(host.DELETE('/api/projects/{projectId}/branches/{branchId}/upstream', target)))}>
                {branch.name} stops taking changes from {link.upstreamProject}/{link.upstreamBranch} and can't send any back. Its files and history stay, and
                you can link it again later.
            </ConfirmDialog>
        )
    }

    const moved = link !== undefined && upstream !== undefined && upstream.id !== link.upstreamBranchId
    return (
        <Modal title={link ? `Upstream of ${branch.name}` : `Link ${branch.name} to an upstream`} onClose={onClose} footer={
            <>
                {link && <button type="button" className="button danger upstream-unlink" disabled={busy} onClick={() => setUnlinking(true)}>Unlink…</button>}
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="upstream-form" className="button primary" disabled={!ready}>
                    <Icon name="cloud" size={14}/>
                    {busy ? 'Saving…' : link ? 'Save' : 'Link'}
                </button>
            </>
        }>
            <form id="upstream-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                {choices.length === 0 ? (
                    <p className="muted">An upstream is a branch of another project, such as a shared engine. You can't see any other project on this server.</p>
                ) : (
                    <p className="muted">{branch.name} takes its files from this branch of another project, such as a shared engine.</p>
                )}
                <label className="field">
                    <span>Project</span>
                    <select name="upstream-project" value={upstreamProject} onChange={e => pickProject(e.target.value)} disabled={choices.length === 0} autoFocus>
                        {!upstreamProject && <option value="">Pick a project</option>}
                        {choices.map(p => <option key={p.id} value={p.id}>{p.name}</option>)}
                    </select>
                </label>
                <label className="field">
                    <span>Branch</span>
                    <select name="upstream-branch" value={upstream?.id ?? ''} onChange={e => setPicked(e.target.value)} disabled={branches.length === 0}>
                        {branches.length === 0 && <option value="">{loaded.loading && upstreamProject ? 'Loading…' : upstreamProject ? 'No branches' : 'Pick a project first'}</option>}
                        {branches.map(b => <option key={b.id} value={b.id}>{b.name}</option>)}
                    </select>
                    {loaded.error && !loaded.loading && <small className="field-error">{loaded.error.message}</small>}
                </label>
                <label className="field">
                    <span>What it owns</span>
                    <select name="upstream-owns" value={listed ? 'listed' : 'auto'} onChange={e => setListed(e.target.value === 'listed')}>
                        <option value="auto">All its top-level folders and files</option>
                        <option value="listed">Only the folders and files I list</option>
                    </select>
                    {listed && <input name="upstream-paths" value={paths} onChange={e => setPaths(e.target.value)} spellCheck={false} autoComplete="off" placeholder="e.g. Engine, Templates"
                                      aria-label="Folders and files it owns"/>}
                    <small>Only changes to these are sent back to the upstream.{listed ? ' Separate them with commas.' : ''}</small>
                </label>
                <label className="check-field">
                    <input type="checkbox" name="upstream-readonly" checked={readOnly} onChange={e => setReadOnly(e.target.checked)}/>
                    <span>Read-only on {branch.name} <small className="muted">Refuses submits to what the upstream owns, so it's only changed there.</small></span>
                </label>
                {(!link || moved) && (
                    <p className="muted">
                        No files change yet: use <b>Merge incoming changes</b> afterwards to take the upstream's files in.
                    </p>
                )}
                {link && <p className="muted">This applies to {branch.name} only. Branches already made from it keep their own upstream.</p>}
            </form>
        </Modal>
    )
}
