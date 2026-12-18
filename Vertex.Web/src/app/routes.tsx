import {createHashRouter, Navigate} from 'react-router'
import {hasDesktopHost} from '../host/client'
import {AppLayout} from './AppLayout'

// Hash routes (#/history) work in both hosts without server-side fallbacks: the desktop app's local server and
// Vertex.Server, which serves the same build from its wwwroot. The sidebar's sections are the top-level routes;
// Workspace is desktop only. Tasks and Bugs are previews with sample data, reachable from the command palette.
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
                    {path: 'history', element: <Navigate to="/history" replace/>},
                ],
            },
            {path: 'history', lazy: async () => ({Component: (await import('../features/history/HistoryPage')).HistoryPage})},
            {path: 'branches', lazy: async () => ({Component: (await import('../features/branches/BranchesPage')).BranchesPage})},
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
