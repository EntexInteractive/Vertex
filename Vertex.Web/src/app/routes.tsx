import {createHashRouter, Navigate} from 'react-router'
import {hasDesktopHost} from '../host/client'
import {AppLayout} from './AppLayout'

// Hash routes (#/history) work in both hosts without server-side fallbacks: the desktop app's local server and
// Vertex.Server, which serves the same build from its wwwroot. The sidebar's sections are the top-level routes;
// Workspace is desktop only, Users only for server admins and people who manage the project's access, and Agents only for server admins. Tasks and Bugs are previews with sample data, reachable from the command palette.
export const router = createHashRouter([
    {
        path: '/account',
        lazy: async () => ({Component: (await import('../features/auth/AccountPage')).AccountPage}),
    },
    {
        path: '/',
        Component: AppLayout,
        children: [
            {index: true, element: <Navigate to={hasDesktopHost() ? '/workspace' : '/history'} replace/>},
            {
                path: 'workspace',
                lazy: async () => ({Component: (await import('../features/workspace/WorkspaceLayout')).WorkspaceLayout}),
                children: [
                    {index: true, element: <Navigate to="changes" replace/>},
                    {path: 'changes', lazy: async () => ({Component: (await import('../features/changes/ChangesPage')).ChangesPage})},
                    {path: 'files', lazy: async () => ({Component: (await import('../features/workspace/FilesTab')).FilesTab})},
                    {path: 'stashes', lazy: async () => ({Component: (await import('../features/workspace/StashesTab')).StashesTab})},
                    {path: 'shelves', lazy: async () => ({Component: (await import('../features/workspace/ShelvesTab')).ShelvesTab})},
                    {path: 'history', element: <Navigate to="/history" replace/>},
                ],
            },
            {path: 'history', lazy: async () => ({Component: (await import('../features/history/HistoryPage')).HistoryPage})},
            {path: 'branches', lazy: async () => ({Component: (await import('../features/branches/BranchesPage')).BranchesPage})},
            {path: 'builds/:number?/:job?', lazy: async () => ({Component: (await import('../features/builds/BuildsPage')).BuildsPage})},
            {
                path: 'users',
                lazy: async () => ({Component: (await import('../features/users/UsersLayout')).UsersLayout}),
                children: [
                    {index: true, lazy: async () => ({Component: (await import('../features/users/UsersLayout')).UsersIndex})},
                    {path: 'accounts', lazy: async () => ({Component: (await import('../features/users/AccountsTab')).AccountsTab})},
                    {path: 'access', lazy: async () => ({Component: (await import('../features/users/AccessTab')).AccessTab})},
                    {path: 'groups', lazy: async () => ({Component: (await import('../features/users/GroupsTab')).GroupsTab})},
                    {
                        path: 'services', lazy: async () => {
                            const [{ServicesTab}, {AdminOnly}] = await Promise.all([import('../features/users/ServicesTab'), import('../features/users/UsersLayout')])
                            return {Component: () => <AdminOnly><ServicesTab/></AdminOnly>}
                        },
                    },
                ],
            },
            {path: 'agents', lazy: async () => ({Component: (await import('../features/agents/AgentsPage')).AgentsPage})},
            {path: 'tasks', lazy: async () => ({Component: (await import('../features/tasks/TasksPage')).TasksPage})},
            {path: 'bugs', lazy: async () => ({Component: (await import('../features/bugs/BugsPage')).BugsPage})},
            {path: 'graph', element: <Navigate to="/branches" replace/>},
            // Addresses from before the Workspace section.
            {path: 'changes', element: <Navigate to="/workspace/changes" replace/>},
            {path: 'locks', element: <Navigate to="/workspace/files?filter=Locked" replace/>},
            {path: '*', element: <Navigate to="/" replace/>},
        ],
    },
])
