# Vertex.Gui

Photino desktop app (assembly `Vertex`) that hosts the shared web UI from `../Vertex.Web` and a local ASP.NET Core API
for it. See the root AGENTS.md for project-wide rules and `ReadMe.md` for how the bridge works.

- `Program.cs` builds the `WebApplication` (Kestrel on loopback, embedded static files, controllers), starts it, then
  opens the window on it. Keep everything before `builder.Build()` side-effect free: the build-time OpenAPI generator
  runs `Main` and stops at `Build()`.
- The UI talks to C# only through HTTP controllers in `Controllers/`, called from `Vertex.Web/src/host/client.ts`.
  To add a call, add a controller action, build this project in Debug (only that writes `Vertex.Web/src/host/host-api.json`), run
  `npm run gen:host` in `Vertex.Web`, and commit the C# change, `host-api.json` and `host-api.d.ts` together. The
  browser gets the same API from `Vertex.Server/Web`, so the DTOs of everything that doesn't need a workspace live in
  `Vertex.Core/Web/WebApi.cs`, and a change to those routes goes into both hosts.
- `Hosting/ServerList.cs` is the login screen's server list (`servers.json` next to the CLI's credentials), served by
  `SessionController` (`GET`/`DELETE /api/session/servers`, `POST /api/session/server` to switch). Logging in to a
  server adds it; switching sets `vx config server`, like logging in does.
- `Hosting/HostSecurityMiddleware.cs` guards every `/api` route (token, `Host`, `Origin`). Never bind to anything but
  loopback, never add a CORS policy, never return or log the token or a saved login token.
- Push state changes to the UI with `HostEvents.Publish`; don't make the UI poll.
- `Hosting/WorkspaceFiles.cs` serves the Workspace section's Files tab (`GET /api/workspaces/current/files`): one
  folder tree per workspace status, built from the index, the cached locks, the last scan and the head changes since
  the synced revision. A folder request costs only its children; keep it that way (no whole-workspace responses).
- Call the Vertex server through `ServerSession.Connect` and let exceptions reach `ServerErrorHandler`, or throw
  `HostProblemException` with a message that names the fix. Don't catch and swallow server errors in controllers.
- `Hosting/WorkspaceRegistry.cs` holds the open workspace, the recent list (`workspaces.json` next to the CLI's
  credentials, with each workspace's project id so the project switcher can find it) and the one `WorkspaceMonitor` that locks files as they're saved. Anything that touches the workspace
  index runs inside `ExclusiveAsync`, which pauses the monitor. Monitor results reach the UI as `workspace.changed`
  (rescan), `workspace.activity`, `workspace.lockConflict` and `workspace.problem` events.
- `Hosting/OperationRunner.cs` runs one long operation (submit, sync, revert, stash, shelve, unshelve, switch, clone) at a time in the
  background and pushes `operation.progress` / `operation.done`. The operations themselves are the Vertex.Workspaces ones
  (`WorkspaceSubmit`, `WorkspaceSync`, ...) the CLI runs too; don't copy their logic here.
- `Hosting/DesktopShell.cs` is the native folder picker and "show in file manager".
- `../Vertex.React.targets` embeds the web build at build time. This project has no UI source folder of its own.

Build: `dotnet build Vertex.Gui/Vertex.Gui.csproj` from the repository root, then check the interaction in the running
app (`dotnet run --project Vertex.Gui`, or `-- -debug` with `npm run dev` for hot reload).
