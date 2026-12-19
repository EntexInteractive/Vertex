# Vertex.Mirror

`VertexMirror`, a hosted service (Docker, systemd, Windows Service) that keeps Vertex branches in step with git
repositories and/or Perforce depot paths, both ways, as many as its `config.yml` lists. User docs: the wiki's
`tools/mirroring.md`. See the root AGENTS.md for project-wide rules.

```sh
# against the local compose stack, with a service token from 'vx service create vertex-mirror --server http://127.0.0.1:5000'.
# The first run writes a starter <root>/config.yml: set server: http://127.0.0.1:5000, the token, poll: 10s and a
# mirror with git: { url: /path/to/bare.git }. It's picked up within seconds, no restart.
dotnet run -c Release --project Vertex.Mirror -- --root /tmp/mirror
```

## Shape

- `MirrorApp.cs`: host (Windows Service, systemd, Serilog with `{Mirror}` from the log scope). Finds the root
  (`--root`, `VX_MIRROR_ROOT`, platform default); never exits on bad config.
- `MirrorConfig.cs`: the root folder and `config.yml` (YamlDotNet, underscored keys, unknown keys are errors with
  line numbers). Shared top-level settings plus `mirrors:`; `${NAME}` expands environment variables; paths are
  relative to the root. Validates everything up front into one `MirrorSettings` per mirror. `server` has no default
  on purpose. New settings go here, in `config.example.yml` (the embedded starter) and in the docs page's table.
- `MirrorSettings.cs`: one resolved mirror (`Name` = `project/branch`, `Work` = `<root>/work/<project>-<branch>`,
  `Authors`), plus `GitSettings` (incl. `SigningKey`) / `PerforceSettings` / `GitHubRepository`.
- `MirrorHost.cs`: the `BackgroundService`. Takes `<root>/.lock` (one process per root; unwritable roots are retried
  with the chown fix), writes the starter config, checks `config.yml`'s timestamp every 3 s, and on a valid change
  restarts all runners; an invalid one is logged and the running mirrors keep going. Keeps `<root>/.health` fresh.
- `MirrorHealth.cs`: `<root>/.health` (status line, rewritten on change and every 15 s) and `VertexMirror health`,
  the image's HEALTHCHECK: unhealthy when the file is missing or over 2 minutes old, or no valid config is running.
- `MirrorRunner.cs`: one mirror. Connects (`VertexBranch.ConnectAsync`), builds one `SideMirror` per side, and runs
  cycles serially. Wake-ups come from the project event stream (`revision` events not from the mirror's own
  workspace id, and `resync`) and a `poll` timer, merged through a channel of size 1. Failed cycles back off (15 s
  doubling to 10 min). Setup and access errors (`MirrorSetupException`, refused token) are logged with the fixing
  command and retried every 5 minutes, never a crash loop. Runners are independent: one failing never stops another.
- `SideMirror.cs`: one cycle for one side. All sync state comes from trailers (`Trailer.cs`), never a state file:
  `Vertex-Revision: N` on the side's commits, `Git-Commit:` / `Perforce-Change:` / `GitHub-Pull-Request:` on Vertex
  revisions. The in-memory sync point is dropped on any failure and found again from trailers. Order: refresh the
  side, bring in foreign changes (each checked out and scanned, submitted against the files at its parent; files
  changed or locked in Vertex since then keep Vertex's version and are committed back as a fix-up), send out new
  revisions, verify everything every `verify` on quiet cycles, publish, then pull-request finishing and
  landing. The side head is taken at the start of the cycle, so a Perforce submit racing the mirror's own is picked
  up next cycle.
- `IMirrorSide.cs`: what a side does (refresh, line of changes, checkout, commit, publish).
  `Git/GitSide.cs` (first-parent line of one branch; merge commits for landed pull requests; `GitTool.cs` turns off
  every line-ending conversion) and `Perforce/PerforceSide.cs` (owns client `vx-mirror-<project>-<branch>`, tickets
  and trust under the work folder, `LineEnd: share`).
- `Git/GitHubApp.cs`: App JWT -> installation token (refreshed before expiry), bot identity, REST calls.
  `Git/GitCredentials.cs`: credentials reach git through `GIT_CONFIG_*` environment variables, never arguments.
- `Git/PullRequestLander.cs`: Git Fusion-style landing. Labelled, non-draft pull requests into the mirrored branch
  are submitted as one revision against the merge-base's files, all or nothing; conflicts, locks or bad paths refuse
  it with a comment and remove the label. The outbound merge commit's second parent is the PR head, so GitHub marks it
  merged.
- `VertexBranch.cs`: the Vertex side through the `Vertex.Core` interfaces (gRPC-Web). Its workspace id is derived from
  server/project/branch, so its own events are recognisable across restarts.
- `Scanner.cs` (stat-cached FastCDC hashing of a working tree), `ExternalTool.cs` (git/p4 without a shell, never
  prompts), `P4.cs`, `Progress.cs` (log lines for steps over 10 s), `Format.cs`, `WorkFolder.cs`.

Packaging: `Dockerfile` (git included; p4 only with `--build-arg P4=1`, it's proprietary), the `mirror` profile in
`docker-compose.yml`, `vertex-mirror.service`, `config.example.yml`, and the `vertex-mirror` image jobs in
`build-latest.yml` / `publish-release.yml` (through `server-image.yml`).

## Testing

No unit tests: run it against the local compose stack with a throwaway project and a local bare git repository (a
`git clone --bare` of this repo makes a realistic import: ~115 first-parent commits in about 25 s). Check the import
ends with a clean "Verified" line, that a `vx submit` reaches the bare repo within a couple of seconds, that a restart
neither repeats nor skips revisions, and that a direct push (including one touching a file changed or locked in
Vertex) comes in with the fix-up described above.
