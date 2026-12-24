# Vertex.Web

React + TypeScript + Tailwind CSS web UI, built with Vite. See the root AGENTS.md for project-wide rules.

- `README.md` describes the folder layout: the shell in `src/app/`, shared components in `src/components/`, one folder
  per area in `src/features/`, each with its own stylesheet imported from `src/styles/index.css` in cascade order.
- The shell is an app-wide top bar (`app/layout/TopBar.tsx`: project with its workspaces, branch, Sync with server,
  then Refresh / Terminal / Explorer while a workspace of the project is open) and an icon rail of sections
  (Workspace, History, Branches, Builds, Users, Agents) named in hover tooltips. Workspace is desktop only: it never shows in the browser,
  and everything about the local workspace (changes, files, locks) lives in its Changes and Files tabs. Its Stashes
  tab lists local stashes and its Shelves tab the project's shelves (server-side, read through the desktop host).
  Every branch switch goes through `useSwitchBranch()`, which asks what to do with local changes first. Users (`vx user`
  and `vx access`) shows only to people who could run those commands, from `useSession().permissions`
  (`GET /api/permissions`): its Users tab for server admins, its Access tab for manage access to the project. Gate any
  future admin-only screen the same way, and let the server's own check be the real one. Agents (`vx agent`,
  `features/agents/`) is for server admins only. It follows `/api/agents/events` (`useEventStream`, Server-Sent Events
  both hosts answer, in the browser too) and reloads its list on each burst of agent events and on `resync`. Builds
  (`features/builds/`) does the same with `/api/projects/{id}/builds/events`, and streams a job's log from
  `/api/builds/jobs/{number}/log`: `useJobLog` reconnects at the next line, keeps at most 200,000 lines in the page (earlier
  ones load as parts) and `JobLogView` renders only the rows in view. Logs have no `vx` command on purpose. Server
  sections show the selected project (`useSession().project`) and the top bar's branch (`useShownBranch()`).
- Detail panes use `DetailTabs` from `components/ui.tsx`, with **Diff** first where files are shown
  (`DiffPlaceholder` until diffs exist).
- Colors come from the variables in `src/styles/tokens.css`; don't add new hex values. The login screen is built from
  the shared `.field`, `.button` and `Banner` like a dialog; its background is the app's own unless
  `features/auth/loginBackground.ts` returns an image from `src/assets`. Hang any future per-user or per-server
  background choice off that function. Server terms follow the root
  AGENTS.md and the CLI: revisions (`#1234`), submit, sync, fetch (preview incoming revisions, like `vx fetch`) and
  switch; never commits, push, pull or checkout.
- Pages for features that don't exist yet use `src/mocks/sampleData.ts` and must say so with `preview` on `ViewFrame`
  (or a `preview-tag`). Never mix made-up data into a screen without that tag.
- One build serves two hosts: `Vertex.Server` serves it from `wwwroot` and `Vertex.Gui` embeds it. Keep
  `base: './'` in `vite.config.ts` so asset URLs stay relative, and don't assume a browser-only or desktop-only
  environment.
- `src/host/` is the typed client for the UI's API. Two hosts answer the same routes: the desktop app's local API
  (`Vertex.Gui/Controllers`, per-launch token) and, in the browser, the server that served the page
  (`Vertex.Server/Web`, login cookie plus the `X-Vertex-Client` header). The server has everything but the workspace
  and operation routes, so the browser is the desktop app without workspaces: check `hasDesktopHost()` before
  showing or calling anything that needs local files. `host-api.json` is written by building `Vertex.Gui` and
  `host-api.d.ts` is generated from it by `npm run gen:host` (part of `npm run build`); never edit either by hand.
  Call the API with `call(host.GET(...))` or `useHostQuery`. A new server-side call needs the same action in both
  hosts.
- Building either .NET host runs `npm ci` and `npm run build` here, so the build must pass from a clean install.
- Keep `package-lock.json` in sync with dependency changes.

From this directory: `npm ci` installs dependencies, `npm run dev` starts hot reload, `npm run lint` lints and
`npm run build` type-checks and bundles. For the desktop app with hot reload, run `npm run dev` and start Vertex.Gui
with `-debug`; Vite proxies `/api` to it.
