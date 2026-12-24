# Vertex.Cli

The `vx` command line client, built on Spectre.Console.Cli. See the root AGENTS.md for project-wide rules.

- `Program.cs` sets up logging (`-log` enables debug output) and runs a single command, or an interactive prompt
  when started without arguments. `Startup.cs` registers every command; a command class does nothing until it is
  registered there.
- Commands are grouped by area: `Workspaces/` (`init`, `clone`), `Files/` (`status`, `submit`, `sync`, `fetch`, `revert`, `stash`, `shelve`, `unshelve`;
  `WorkspaceSettings.cs` has their shared settings, the linked-workspace lookup and path filtering), `Branches/`
  (`branch`, `switch`, `merge`, `upstream`; `MergeOutput` is shared with `submit --merge-to` and prints merge chains with `PrintAutoMerges`, and its `FindBranchAsync` resolves `upstream` and `<project>/<branch>` names; `UpstreamOutput` holds the upstream lookups and the "upstream has new revisions" hint `vx sync` prints; `vx branch` scans for unsubmitted changes before creating a branch from the workspace's branch; `vx branch -d` on the project's default branch (`VProject.DefaultBranchId`) is refused while other branches exist, otherwise it asks before deleting the whole project and then unlinks the workspace with `VWorkspace.Unlink`, keeping the files), `Projects/` (project resolution shared by `access` and `branch`; projects are created by `vx init`, with `--upstream` for one that takes its files from another project), `Profiles/`, `Net/` (`info`), `Utils/`.
- Submit, sync, revert and switch logic lives in `Vertex.Workspaces` (`WorkspaceSubmit`,
  `WorkspaceSync`, `WorkspaceRevert`, `WorkspaceSwitch`) so the desktop app runs the same code; the commands here parse
  options, call it with `ConsoleReporter.Instance` (spinners and progress bars) and print the outcome.
  `Files/SyncOutput.cs` prints sync conflicts and transfer totals.
- `WorkspaceSync` is the sync `vx sync` (`-r` for any revision), `vx switch` and `vx clone` run: one listing from
  `GetHeadChanges`, downloads only files whose content id differs from the index, and when the listing is full
  (`HeadChanges.Full`: a first sync, an older revision, or a new branch) removes tracked files that aren't in it.
  `vx sync -c` (`--clean`, `WorkspaceSync.RunAsync` with `clean`) first discards local changes so the workspace
  matches the branch exactly: new files are deleted (`WorkspaceSync.DeleteFile`, which also removes emptied folders),
  the rest restored with `WorkspaceRevert.RestoreAsync`, then it rescans and syncs; the sync's lock reconcile releases their locks. Ignored
  files are never touched.
  `switch` refuses while there are local changes unless `--stash`, `--carry` or `--shelve` (with `-m`) puts them aside, forgets the old branch's locks (`WorkspaceLocks.ForgetBranch`),
  switches `.vx/config` first and then syncs from revision 0, so an interrupted switch is finished by `vx sync`.
  The interactive session restarts its `WorkspaceMonitor` when a command changed the branch.
- `Files/FetchCommand.cs` (`vx fetch`) changes no files and never scans: it lists the branch's revisions after the
  index's synced revision (`GetRevisions`, paged by 1,000; the newest 20 printed) and runs `WorkspaceLocks.RefreshAsync`
  so the lock mirror and read-only flags are current, then prints the upstream hint. A workspace at synced revision 0
  (never synced, or a sync left conflicts) gets one line with the branch's latest instead of the whole history.
  Outside any workspace it first links the current folder to `[project]` (the folder's name by default) and `-b`
  (default `main`) without downloading, sharing `CloneCommand.FindAsync` with `vx clone`. The index stays empty at
  synced revision 0, so nothing counts as deleted, new files submit normally, a submit over a server file the
  workspace never had is refused as out of date (base id null), and `vx sync` later downloads the whole branch.
- `Files/StashCommands.cs` (`vx stash`, `push [paths]`, `list`, `show`, `pop`, `apply`, `drop`) wraps `WorkspaceStash`;
  paths need `push` because a Spectre branch's default command can't take arguments. Pop and apply
  return 1 when files stayed in the stash because they changed since, and name the fixes (`--force` keeps the stashed
  version, `drop` keeps what's there). `drop` asks first unless `--force`, since a stash exists only on this machine.
- `Files/ShelveCommands.cs` (`vx shelve`, `push [paths]`, `list [--all]`, `show`, `delete`, and the top-level
  `vx unshelve <number>`) wraps `WorkspaceShelve`. Making a shelf needs write access, viewing and unshelving read,
  deleting the owner or a project admin (the server decides). Unshelve returns 1 when files were left out as
  conflicts and names `--force`. `StashShowCommand.PrintChange` colors entries for both.
- `Files/TransferDisplay.cs` formats the progress bars `ConsoleReporter` draws from an operation's phases (fed by the
  `TransferProgress` that `FilesInterface.UploadAsync`/`DownloadAsync` fill once per batch).
- Shared options live in settings classes: `NetworkSettings` (`--server`, default `http://127.0.0.1:5000`),
  `ProjectSettings`, `BranchSettings` and `FilesSettings`. Extend these instead of redeclaring options.
- Server calls go through the interfaces in `Vertex.Core/Net/Interfaces`, and workspace logic belongs in
  `Vertex.Workspaces`. Keep commands thin: parse, call, print.
- Create interfaces with `new XInterface(settings.ServerAddress, settings.Token)`. `ServerAddress` resolves
  `--server`, then the workspace's server, then `vx config server` (`UserConfig`), then the default; `Token` comes from `vx login` (`CredentialStore`).
  A 401 throws `NotLoggedInException`, which `Program`'s error handler prints as one line naming `vx login`; don't
  handle it per command. Print other server failures with `ServerErrors.Print`.
- `Auth/` holds `login`, `logout` and password prompts; `Users/`, `Groups/` and `Access/` hold permission commands; `Agents/` holds `vx agent` (build agents, server admins
  only), with `vx agents` registered as shorthand for `vx agent list`; `Builds/` holds `vx build` (`run`, `list`, `show`,
  `log`, `cancel`), with `vx builds` as shorthand for `vx build list`. `vx build log` writes lines straight to stdout, not through
  Spectre (which wraps them), and drops terminal commands other than colors.

UX rules (ease of use is the top priority):

- Default to the current folder and to the workspace's project and branch. The common case shouldn't need flags.
- Make commands safe to re-run. Ask for confirmation only before destructive server-side actions (for example
  `vx branch -d`).
- Report an error as one red line that names the fix, e.g. "Project 'X' already exists. Use 'vx clone X' to get
  its files here."
- Escape user-supplied text with `Markup.Escape` before printing it as markup.
- Keep existing command names, option names, defaults and exit codes (0 for success, non-zero for failure).

Build: `dotnet build Vertex.Cli/Vertex.Cli.csproj` from the repository root. The output is `vx` in
`Vertex.Cli/bin/<Configuration>/net10.0/`. Run the affected command against a local server to verify a change.
