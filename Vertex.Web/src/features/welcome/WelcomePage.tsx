import {useSession} from '../../app/session'
import {useShell} from '../../app/shell'
import {useWorkspace, workspacesOf} from '../../app/workspace'
import {Icon, type IconName} from '../../components/Icon'
import {Banner} from '../../components/ui'
import {formatRelativeTime} from '../../lib/format'

/**
 * The Workspace section when this computer has no workspace of the selected project: clone it (the obvious next
 * step), open a folder that has one, or start a new project. Other projects' workspaces are listed below.
 */
export function WelcomePage() {
    const {session, project} = useSession()
    const {recent, open, browse, fail, statusError} = useWorkspace()
    const {openDialog} = useShell()
    const mine = workspacesOf(recent, project).filter(r => r.exists)
    const others = recent.filter(r => r.exists && !mine.includes(r))

    const run = (action: () => Promise<void>) => {
        action().catch((error: unknown) => fail(error instanceof Error ? error.message : String(error)))
    }

    return (
        <div className="welcome">
            <div className="welcome-inner">
                {project ? (
                    <>
                        <h1>{project.name} isn't on this computer yet</h1>
                        <p className="lead">
                            Clone it to get its files in a folder of your choice. History stays on the server
                            {session?.server ? <> at <b>{session.server}</b></> : null}; your workspace only holds the files.
                        </p>
                    </>
                ) : (
                    <>
                        <h1>Let's get you a workspace</h1>
                        <p className="lead">
                            A workspace is a folder on this computer that holds a project's files. History stays on the server
                            {session?.server ? <> at <b>{session.server}</b></> : null}.
                        </p>
                    </>
                )}
                {statusError && <Banner tone="error">{statusError.message}</Banner>}
                <div className="welcome-actions">
                    <WelcomeCard icon="download" title={project ? `Clone ${project.name}` : 'Clone a project'}
                                 text={project ? 'Download its latest files into a new folder.' : 'Get the files of a project that\'s already on the server.'}
                                 primary onClick={() => openDialog('clone', project?.id)}/>
                    <WelcomeCard icon="folder" title="Open a workspace" text="A folder you cloned before, here or with vx." onClick={() => run(browse)}/>
                    <WelcomeCard icon="plus" title="New project" text="Turn a folder into a new project. Its files become your first submit." onClick={() => openDialog('new')}/>
                </div>
                {mine.length > 0 && <RecentList title={`${project?.name} on this computer`} items={mine} onOpen={root => run(() => open(root))}/>}
                {others.length > 0 && <RecentList title={project ? 'Other workspaces' : 'Recent'} items={others} onOpen={root => run(() => open(root))}/>}
            </div>
        </div>
    )
}

function RecentList({title, items, onOpen}: {title: string; items: ReturnType<typeof workspacesOf>; onOpen: (root: string) => void}) {
    return (
        <section className="welcome-recent">
            <h2>{title}</h2>
            {items.map(item => (
                <button key={item.root} type="button" onClick={() => onOpen(item.root)}>
                    <Icon name="folder" size={16}/>
                    <span>
                        <b>{item.project ?? item.name}</b>
                        <small>{item.root}</small>
                    </span>
                    <em>{item.branch ?? 'main'}</em>
                    <time>{formatRelativeTime(item.lastOpened)}</time>
                </button>
            ))}
        </section>
    )
}

function WelcomeCard({icon, title, text, onClick, primary}: {icon: IconName; title: string; text: string; onClick: () => void; primary?: boolean}) {
    return (
        <button type="button" className={`welcome-card ${primary ? 'primary' : ''}`} onClick={onClick}>
            <span className="welcome-icon"><Icon name={icon} size={20}/></span>
            <b>{title}</b>
            <small>{text}</small>
        </button>
    )
}
