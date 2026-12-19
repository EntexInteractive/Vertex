import {type FormEvent, useMemo, useState} from 'react'
import {canManageUsers, useSession} from '../../app/session'
import {Avatar} from '../../components/Avatar'
import {EmptyState} from '../../components/EmptyState'
import {Icon} from '../../components/Icon'
import {Banner, ConfirmDialog, Modal, PaneHeader} from '../../components/ui'
import {VirtualList} from '../../components/VirtualList'
import {call, host, type HostSchemas} from '../../host/client'
import {useHostQuery} from '../../host/useHost'
import {plural} from '../../lib/format'
import {When} from './AccountsTab'
import {errorText} from './errorText'
import {UsersTabs} from './UsersLayout'

type Group = HostSchemas['GroupDto']

const ROW_HEIGHT = 48

/**
 * Every group, like `vx group list`. Server admins create and delete groups and change their members (`vx group
 * create`, `delete`, `add`, `remove`); people who manage a project's access see the same list read-only, to know whom
 * a group grant reaches. Click a group for its members.
 */
export function GroupsTab() {
    const {permissions} = useSession()
    const admin = canManageUsers(permissions)
    const [reload, setReload] = useState(0)
    const [query, setQuery] = useState('')
    const [notice, setNotice] = useState<string>()
    const [error, setError] = useState<string>()
    const [creating, setCreating] = useState(false)
    const [open, setOpen] = useState<string>()
    const [deleting, setDeleting] = useState<Group>()
    const [busy, setBusy] = useState(false)

    const groups = useHostQuery(signal => call(host.GET('/api/groups', {signal})), [reload])
    const needle = query.trim().toLocaleLowerCase()
    const visible = useMemo(() => (groups.data ?? []).filter(g => !needle || g.name.toLocaleLowerCase().includes(needle)), [groups.data, needle])

    const remove = async (group: Group) => {
        setBusy(true)
        setError(undefined)
        try {
            await call(host.DELETE('/api/groups', {params: {query: {name: group.name}}}))
            setNotice(`Deleted the group ${group.name} and its access in every project.`)
            setReload(n => n + 1)
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
            setDeleting(undefined)
        }
    }

    return (
        <div className="users-pane">
            <UsersTabs/>
            <PaneHeader title="Groups" count={groups.data?.length}>
                <button type="button" className="icon-button" title="Refresh" aria-label="Refresh" onClick={() => setReload(n => n + 1)}>
                    <Icon name="refresh" size={15}/>
                </button>
                {admin && (
                    <button type="button" className="button small primary" onClick={() => setCreating(true)}>
                        <Icon name="plus" size={13}/>
                        New group
                    </button>
                )}
            </PaneHeader>
            <div className="changes-toolbar">
                <label className="filter">
                    <Icon name="search" size={13}/>
                    <input value={query} onChange={e => setQuery(e.target.value)} placeholder="Search groups"/>
                </label>
            </div>
            {groups.error && <Banner tone="error">{groups.error.message}</Banner>}
            {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
            {notice && <Banner tone="success" onDismiss={() => setNotice(undefined)}>{notice}</Banner>}
            {!admin && <p className="users-hint muted">Only server admins change groups. Give a group access to this project in the Access tab.</p>}
            <div className="users-columns groups" aria-hidden="true">
                <span/>
                <span>Group</span>
                <span>Members</span>
                <span>Created</span>
                <span/>
            </div>
            <div className="changes-list">
                {groups.loading && !groups.data ? (
                    <EmptyState icon="clock" title="Loading groups…"/>
                ) : visible.length === 0 ? (
                    <EmptyState icon="users" title={needle ? 'No matching groups' : 'No groups yet'}>
                        {needle ? 'Try another search.' : admin ? 'Make one to give a team access to projects in one grant.' : undefined}
                    </EmptyState>
                ) : (
                    <VirtualList items={visible} rowHeight={ROW_HEIGHT} label="Groups" render={item => (
                        <div className="users-row groups clickable" role="row" onClick={() => setOpen(item.name)} title={`Show ${item.name}'s members`}>
                            <span className="group-badge"><Icon name="users" size={13}/></span>
                            <span className="users-name"><b>{item.name}</b></span>
                            <span>{plural(item.members, 'member')}</span>
                            <When at={item.createdAt}/>
                            {admin ? (
                                <button type="button" className="icon-button row-menu revoke" title={`Delete ${item.name}`} aria-label={`Delete ${item.name}`} disabled={busy}
                                        onClick={event => {
                                            event.stopPropagation()
                                            setDeleting(item)
                                        }}>
                                    <Icon name="trash" size={14}/>
                                </button>
                            ) : <span/>}
                        </div>
                    )}/>
                )}
            </div>
            {creating && (
                <NewGroupDialog onClose={() => setCreating(false)} onCreated={group => {
                    setCreating(false)
                    setNotice(`Created the group ${group.name}. Add members, then give it access in the Access tab.`)
                    setReload(n => n + 1)
                    setOpen(group.name)
                }}/>
            )}
            {open && <MembersDialog name={open} admin={admin} onClose={() => setOpen(undefined)} onChanged={() => setReload(n => n + 1)}/>}
            {deleting && (
                <ConfirmDialog title={`Delete ${deleting.name}`} confirm="Delete group" danger busy={busy} onConfirm={() => void remove(deleting)} onClose={() => setDeleting(undefined)}>
                    The group and its access grants in every project go away. Its {plural(deleting.members, 'member')} keep any access from their own grants or other groups.
                </ConfirmDialog>
            )}
        </div>
    )
}

/** `vx group create`. */
function NewGroupDialog({onClose, onCreated}: {onClose: () => void; onCreated: (group: Group) => void}) {
    const [name, setName] = useState('')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const submit = async (event: FormEvent) => {
        event.preventDefault()
        if (!name.trim() || busy) return
        setBusy(true)
        setError(undefined)
        try {
            onCreated(await call(host.POST('/api/groups', {body: {name: name.trim()}})))
        } catch (e) {
            setError(errorText(e))
            setBusy(false)
        }
    }

    return (
        <Modal title="New group" onClose={onClose} footer={
            <>
                <button type="button" className="button" onClick={onClose}>Cancel</button>
                <button type="submit" form="new-group-form" className="button primary" disabled={!name.trim() || busy}>
                    <Icon name="plus" size={14}/>
                    Create group
                </button>
            </>
        }>
            <form id="new-group-form" className="form" onSubmit={submit}>
                {error && <Banner tone="error">{error}</Banner>}
                <label className="field">
                    <span>Name</span>
                    <input value={name} onChange={e => setName(e.target.value)} autoFocus spellCheck={false} autoComplete="off" maxLength={64} placeholder="e.g. artists"/>
                    <small>Letters, digits, '.', '-' and '_'. No user or other group may have the same name.</small>
                </label>
            </form>
        </Modal>
    )
}

/** A group's members (`vx group members`), with add and remove for server admins (`vx group add` / `remove`). */
function MembersDialog({name, admin, onClose, onChanged}: {name: string; admin: boolean; onClose: () => void; onChanged: () => void}) {
    const [reload, setReload] = useState(0)
    const [adding, setAdding] = useState('')
    const [busy, setBusy] = useState(false)
    const [error, setError] = useState<string>()

    const members = useHostQuery(signal => call(host.GET('/api/groups/members', {params: {query: {name}}, signal})), [name, reload])
    const users = useHostQuery(signal => admin ? call(host.GET('/api/users', {signal})) : Promise.resolve([]), [admin])
    const inGroup = new Set((members.data ?? []).map(m => m.username.toLocaleLowerCase()))
    const candidates = (users.data ?? []).filter(u => !u.disabled && !inGroup.has(u.username.toLocaleLowerCase()))

    const change = async (work: () => Promise<unknown>) => {
        setBusy(true)
        setError(undefined)
        try {
            await work()
            setReload(n => n + 1)
            onChanged()
        } catch (e) {
            setError(errorText(e))
        } finally {
            setBusy(false)
        }
    }

    const add = (event: FormEvent) => {
        event.preventDefault()
        const usernames = adding.split(/[,\s]+/).map(u => u.trim()).filter(Boolean)
        if (usernames.length === 0 || busy) return
        void change(async () => {
            await call(host.POST('/api/groups/members', {params: {query: {name}}, body: usernames}))
            setAdding('')
        })
    }

    return (
        <Modal title={`${name}: members`} onClose={onClose} footer={<button type="button" className="button" onClick={onClose}>Close</button>}>
            <div className="form">
                {error && <Banner tone="error" onDismiss={() => setError(undefined)}>{error}</Banner>}
                {members.error && <Banner tone="error">{members.error.message}</Banner>}
                {admin && (
                    <form className="grant-row" onSubmit={add}>
                        <label className="filter">
                            <Icon name="user-plus" size={13}/>
                            <input value={adding} onChange={e => setAdding(e.target.value)} list="member-names" placeholder="Usernames to add" spellCheck={false} autoComplete="off" autoFocus/>
                        </label>
                        <datalist id="member-names">
                            {candidates.map(u => <option key={u.username} value={u.username}>{u.displayName}</option>)}
                        </datalist>
                        <button type="submit" className="button primary" disabled={!adding.trim() || busy}>Add</button>
                    </form>
                )}
                <ul className="dialog-list">
                    {members.loading && !members.data ? (
                        <li className="empty">Loading members…</li>
                    ) : (members.data ?? []).length === 0 ? (
                        <li className="empty">No members yet.</li>
                    ) : members.data!.map(member => (
                        <li key={member.username}>
                            <Avatar person={{name: member.displayName}}/>
                            <span className="users-name">
                                <b>{member.displayName}</b>
                                <small>{member.username}{member.disabled ? ' · disabled' : ''}</small>
                            </span>
                            <When at={member.lastLoginAt}/>
                            {admin && (
                                <button type="button" className="icon-button revoke" title={`Remove ${member.username} from ${name}`} aria-label={`Remove ${member.username}`} disabled={busy}
                                        onClick={() => void change(() => call(host.DELETE('/api/groups/members', {params: {query: {name}}, body: [member.username]})))}>
                                    <Icon name="close" size={14}/>
                                </button>
                            )}
                        </li>
                    ))}
                </ul>
                <p className="muted users-note">Members get every grant the group has, on top of their own.</p>
            </div>
        </Modal>
    )
}
