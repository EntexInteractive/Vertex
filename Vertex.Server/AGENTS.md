# Vertex.Server

ASP.NET Core server (assembly `VertexServer`) hosting REST controllers and gRPC services. See the root AGENTS.md for
project-wide rules.

- `ServerApp.cs` wires everything: settings, Serilog, Kestrel (h2c, or HTTP/1.1 + HTTP/2 when TLS is set), DI,
  gRPC-Web, static files for the web UI, controllers and `/healthz` (Postgres and Redis checks). Start here.
- `HealthProbe.cs`: `VertexServer health` asks `/healthz` on loopback over h2c or HTTPS. The image's HEALTHCHECK does
  the same with curl, which is cheaper than starting the runtime every 30 s; keep the two in step.
- Web UI: the server serves `Vertex.Web`'s build from `wwwroot` next to the executable (the static files need no
  login). Its own `dotnet build` doesn't build it (that would race Vertex.Gui's build of the same folder in a solution
  build); the Dockerfile builds it in a Node stage and copies it into the image. Without it every page answers 401, and
  startup logs a warning. `Web/` answers the UI's API for the browser: the same routes and shapes as the desktop app's
  local API (`/api/session`, `/api/projects/...`, `/api/users`, DTOs shared in `Vertex.Core/Web`), minus the workspace
  routes, read straight from the repositories. Mark every `Web/` controller `[WebJson]`, so its JSON matches the
  desktop app's (enums as `UpToDate`, not the REST API's `upToDate`). Rules shared with the REST API live in one
  service both call (e.g. `Users/UserAccounts.cs` for adding and changing users). Browsers can't speak h2c, so the
  browser UI needs TLS.
- `ServerSettings.cs` is the only place that reads configuration (`VX_*` environment variables). It validates every
  setting at startup and reports all errors at once. Add new settings here and document them in the wiki's `server/configuration.md`.
- TLS: `VX_TLS_CERT` and `VX_TLS_KEY` are PEM files, or several separated by `;` and paired in order.
  `TlsCertificateSelector` gives each connection the certificate for the name it asked for (SNI): the first one
  whose DNS names cover it, the first one made out to an IP address when the client connected by IP (no SNI), else
  the first. That lets one port serve a Cloudflare Origin certificate to the tunnel (which verifies it) and a
  private-CA certificate to LAN clients at `https://<lan-ip>:<port>`. Keep the LAN certificate to IP addresses only,
  so it never answers for the tunnel's hostname. Certificates load at startup, and the log lists each one's names.
- Feature folders (`Projects/`, `Branches/`, `Files/`, `History/`, `Shelving/`, `Events/`, `Server/`) each pair a controller or
  gRPC service with a Dapper repository.
- `Shelving/` (not `Shelves/`: the generated gRPC base is `Vertex.Server.Shelves`): shelves (`Shelves.proto`,
  `ShelfService`, `ShelvesRepository`), uncommitted changes uploaded to the server for review, hand-off and preflight.
  Numbers come from `projects.counters.shelf_counter`, so creating or deleting one holds the project row like any
  write and appends `shelf.created`/`shelf.deleted`. Shelving needs write; anyone with read can list, view and
  unshelve; only the owner or a manager can delete. Shelved content is checked stored like a submit's and stays
  live for garbage collection while the shelf exists.
- `Agents/`: build agents and their jobs (`Agents.proto`; user docs in the wiki's `Build-Agents.md`). Agents are
  server-wide principals, not users: their `vxa_` tokens (SHA-256 in `agents.agents`) log in under their own scheme
  (`AgentAuthenticationHandler`, `AgentTokens.Scheme`), reach only `AgentHubService`, and the user handler and fallback
  policy ignore them; keep it that way. `AgentHubService.Listen` is a server stream like `EventFeed.Subscribe`
  (heartbeat 30 s, ends after 30 min); `UpdateJob` is unary. Jobs (`agents.jobs`, `JobsRepository`) belong to a
  project and branch, and every change appends `job.created`/`assigned`/`requeued`/`completed` in the same
  transaction. `JobDispatcher` (one per instance) holds the streams connected to it, wakes on any project event or
  its 30 s tick, and claims the oldest job each idle agent's pools cover in one `FOR UPDATE SKIP LOCKED` statement,
  so instances never hand out a job twice. Presence (`last_seen_at`) is one batched write per instance per minute;
  jobs of an agent that reconnects without them, or goes 2.5 minutes unseen, are requeued and the agent is marked
  disconnected. Every agent change is a server event (`agent.added`/`updated`/`removed`/`connected`/`disconnected`/
  `busy`/`idle`, see `Events/ServerEvents.cs`): dispatchers re-read their agents on admin changes, and the Agents page
  reloads on all of them. `AgentAdmin` holds the rules the REST `AgentsController` and `Web/WebAgentsController`
  share (server admins only).
- `Builds/`: builds of the definitions in a project's `.vertex/builds/*.yml` (format and parser in
  `Vertex.Core/Builds`; user docs in the wiki's `Builds.md`). `BuildDefinitions` lists a branch's definitions from
  `revisions.head` (partial index `idx_head_build_files`; keep the folder literal in the query so the planner uses it)
  and caches parsed files by file id. `BuildsRepository` writes a build (`agents.builds`) and its jobs (`agents.jobs`
  with `build_id`, `job_key`, `role`, `needs`, `condition`, `spec`) in one transaction; jobs start `waiting` and
  `AdvanceAsync` queues or skips them as their needs finish and completes the build, inside the creating or finishing
  transaction. Lock order: build row, then job rows, then the counters row (finishing a job reads its `build_id` first and
  locks the build). A role is pinned to the first agent given one of its jobs (`pinned_agent_id`, an advisory lock per
  build and role in `JobsRepository.PinRoleAsync`); stale agents' waiting jobs are unpinned. `BuildTriggerHandler`
  starts submit builds on `revision.created`/`merge.completed`, once per revision (`uq_builds_submit`). `BuildService`
  holds the rules `BuildsController` uses. Submits that touch `.vertex/builds/` need manage access, and definitions in
  them are parsed before the project lock is taken (`RevisionService.CheckBuildFilesAsync`). Job tokens (`vxj_`,
  `JobTokens`, hash in `agents.jobs.token_hash` while an agent has the job) authenticate as the job's requester but only
  on `JobTokens.AllowedPaths` (the sync calls), and `AccessService.CheckAsync` caps them at read on their own project;
  keep locks out of that list. Running jobs are reported every 30 s, which is how a cancel reaches the agent.
- Job logs (`Builds/JobLogs.cs`, `agents.job_logs`/`job_log_blocks`): `AgentHub.AppendJobLog` stores each batch as a row,
  only when it starts at `next_line` (so repeats and gaps can't corrupt a log) and only from the agent that has the job
  or had it in the last 2 minutes. About 1 MB of rows are merged into one chunk in the chunk store: put the chunk first,
  then swap the rows for it in a transaction; never call S3 with the log's row locked. The chunks belong to no file, so
  `LiveContent` counts them as live. `JobLogReader` streams them, for the desktop app through
  `BuildLogsService.Read` (`Builds.proto`) and for the browser through `WebBuildsController`, woken by `JobLogSignals` (a
  Redis channel carrying only the job id) with a look every 5 s in case a signal is lost. A new `run_id` (the job started
  over) replaces the log. `JobLogMaintenance` deletes logs after `VX_BUILD_LOG_DAYS` and merges what crashed agents left.
  Measured on one machine: 1,000,000 lines (117 MB) stored in 5.8 s, live lines about 1 s behind.
- `Telemetry/VertexMetrics.cs`: Vertex's own OpenTelemetry metrics. With `VX_METRICS_PORT` set, `ServerApp` exports
  them plus the built-in ASP.NET Core, Kestrel, runtime and Npgsql meters for Prometheus on `/metrics`, on that port
  only. Add a counter or histogram there for anything worth graphing, and list it in the wiki's `server/monitoring.md`; never
  write per-request rows to PostgreSQL.
- `History/`: revisions (`RevisionService`, `RevisionsRepository`) and file locks (`LockService`, `LocksRepository`).
  Every transaction that changes revisions or locks first locks the project's row in `projects.counters` (the
  `revision_counter` update, or `EventStore.LockProjectAsync`), so they serialize per project and submit's lock check
  can't race a new lock. That row is held until the commit, so a project does at most one write transaction per
  commit latency: keep the work done while holding it to as few round trips as possible (batch statements with
  `NpgsqlBatch`, never call S3 or other services inside). Lock and unlock requests go through `ProjectWriteQueue`,
  which runs the requests that arrive together for a project in one transaction (one statement each, one commit);
  `vertex.project_lock.held` and `vertex.db.commit` show where the time goes.
  `GetLockEvents` (for one-off commands) reads lock events from the event journal; keep its no-change path free of
  PostgreSQL (the latest seq is cached in Redis under `events:seq:{project}`, branch existence is cached too).
- Branches: creating a branch with a parent copies the parent's `revisions.head` rows (metadata only) in one
  transaction under the project's counters lock and records the parent's head as `branches.base_revision`; without a
  parent the branch starts empty. A branch's head revision is `GREATEST(base_revision, its own latest)`.
  `GetHeadChanges` syncs to the latest from `revisions.head`, or (an older `revision`, or a workspace synced before
  the base) rebuilds the full file list from history along the branch's parent chain
  (`RevisionsRepository.GetFilesAtRevisionAsync`) and sets `full`. Only that slow path reads history.
- Deleting branches (`BranchesRepository.DeleteBranchAsync`, manage access): `projects.default_branch_id` is the
  branch created with the project (usually main). It can only be deleted while it's the last branch, and that deletes
  the project row, which cascades to everything under it. The delete takes the counters lock, then the project row
  `FOR UPDATE`, so no branch is created between the check and the delete. Its content is left to garbage collection
  (below), since chunks are shared across projects, and no event is appended since the project's events go with it.
- Merges (`History/MergesRepository`, `Revisions.Merge`): between any two branches with a common ancestor (parent and
  child either way, or siblings), on file ids only (content is never read or merged). The base (`BaseSql`) is the
  newest state both hold: each branch's holdings are walked through its parent chain and every merge into it
  (`revisions.merges`), also merges by way of other branches (main → release-1.0 → release-2.0 means release-2.0
  holds main), and the branch with the newest revision both hold wins. Following only direct merges between the
  pair gave false conflicts along merge chains. Paths whose head ids differ between the
  branches are compared with their id at the base. Within a project only paths changed since the two shared their files
  are looked at (`ChangedDiffSql`: the own changes along both parent chains below the common ancestor, plus the
  ancestor's between the copy points), so the cost follows the changes, not the file count; with an upstream both file
  lists are joined (`HeadsDiffSql`). Keep `scope` a `MATERIALIZED` CTE over the `@Scope` array (`ReadScopeAsync`, which caches the
  upstream's top-level entries under its head): inlined into the per-row `InScope` test it re-read the upstream's
  whole file list for every differing path. For each path: only the source changed it → take it; only the target → skip;
  both → conflict, which refuses the whole merge unless `resolve` picks a side. The plan is read without the counters
  lock; the write takes it, re-reads both heads and the latest merge in the same round trip, and replans if either
  moved. Locks on the target block the paths a merge would change. Every merge that settles anything is recorded,
  even with no revision, so a settled conflict never comes back.
- Upstreams (`Branches/UpstreamsRepository`, `UpstreamLinks`, `branches.upstreams`): a branch can take its files from
  a branch of another project (a studio engine for a game). It is never a parent (parent chains compare revision
  numbers, which differ per project): taking the upstream in is an ordinary merge revision on the downstream.
  `MergesRepository.MergeAsync` with a `sourceProjectId` runs `MergeLinkedAsync`: the base of a pull is the
  downstream's latest agreement (`revisions.merges.upstream_revision`) with any branch of the upstream's project, so
  after `vx upstream set` moves it from UE5/main to UE5/release the old upstream as last taken in is the base and
  only files both sides changed conflict (none before the first merge), a merge into the
  upstream only compares the paths it owns (`ScopeSql`/`InScope`) and is refused as `Behind` unless the downstream
  has taken in the upstream's head, and every merge between them records `upstream_revision`/`downstream_revision`
  even when it changes no files. Branch creation and merges within a project carry those agreements over
  (`CarryUpstreamsSql`). Read-only links are checked in `RevisionsRepository.SubmitAsync`'s read batch. A merge
  locks only the target project's counters row. `MergesRepository.PreviewAsync` runs the same plan without writing
  (no lock check) for the Branches graph's arrows (`BranchGraphRepository`: ready, conflicts, up to date, behind),
  cached under both heads, the last merge and the paths the upstream owns, so a preview only compares files again after
  either branch moves or the link's paths change. `UpstreamLinks` holds the rules for setting and clearing a link that
  `BranchesController` and the web UI's `WebProjectsController` share.
- Merge chains (`History/AutoMerger`): a branch's `merge_to` (`vx branch --merge-to`) names the branch each of its
  revisions is merged into. `RevisionService.Submit` and `Merge` run the chain right after their revision commits
  (hop by hop, no resolution, stopping at the first hop that conflicts, is locked or has nothing to do) and return
  each hop in `auto_merges`; the revision that started it stands either way, and the next one catches up a missed
  hop. A hop refused because the target has the files locked is recorded in `branches.blocked_merges` (cleared by
  any other outcome), and `MergeChainRetryHandler` (an `IEventHandler` on `lock.released`) runs the chain again from it
  when locks on that target are released, as the user whose revision started it. Conflicts aren't recorded, so they
  aren't retried on every unlock. `BranchesRepository.SetMergeToAsync` rejects missing or unrelated targets and loops;
  a branch others merge into can't be deleted. Every merge's bookkeeping (notify, head cache, metrics) goes through `AutoMerger.PublishAsync`.
- `Events/`: the project event bus. `EventStore` is the journal (`events.events`, gapless seqs per project from
  `projects.counters.event_seq`, one event per operation with a JSON payload). Writers append in their transaction and call
  `INotificationService.NotifyAsync` after commit (see `ProjectCalls.AfterCommitAsync`). `NotificationService` holds
  one Redis pattern subscription (`events:*`) per instance and one `ProjectFeed` per project with live subscribers,
  which reads each new event once and fans it out to every local stream; without Redis it wakes its feeds directly.
  The journal is the truth and Redis only a wake-up, so a lost message delays an event but never loses it.
  `EventFeedService` streams events (`Events.proto`) with 30 s heartbeats and a 30 min maximum per stream.
  `EventDispatcher` runs `IEventHandler`s with durable per-project cursors (`events.cursors`, `FOR UPDATE SKIP
  LOCKED`), at least once and one instance at a time; `LoggingEventHandler` is registered in Development only.
  `EventPruner` deletes events older than 7 days. `ServerEvents` is the other bus, for server-wide live state that
  belongs to no project (build agents): one Redis channel (`server:events`) fanned out to local subscribers, nothing
  recorded. `EventFeed.SubscribeServer` (server admins) starts with a `Resync` so clients load the state first, then
  streams events; `Web/WebAgentsController` serves the same to the browser as Server-Sent Events.
- `Files/FileTransferService.cs` implements `Protos/Files.proto`: existence checks, batched chunk upload, manifests and
  chunk download. Uploads must stay unary because clients use gRPC-Web. `Storage/TransferBudget.cs` limits
  concurrent transfers. `Files/FilesRepository.cs` is the content index (`files.chunks`, `files.manifests`): which
  chunks and manifests are stored, answered for a whole request with one query and recorded with one commit per call.
  Never check existence with one S3 call per id. Condemned content counts as not stored (see garbage collection),
  and positive answers are cached for `FilesRepository.CacheLifetime` (10 min) only; keep that below the minimum grace.
- Garbage collection (`Files/GarbageCollector.cs`, `VX_GC_INTERVAL_DAYS` default 7, `VX_GC_GRACE_DAYS` default 7):
  one instance per run (PostgreSQL advisory lock), due an interval after the last successful `files.gc_runs` row.
  Live = file ids in `revisions.head`, `revisions.changes` or `shelves.files`, the chunks their manifests list, and build log chunks, rebuilt every run
  into the UNLOGGED `files.gc_live_files`/`gc_live_chunks` (binary COPY, flat memory; manifests from before the index
  are read from S3, and any read error stops the run before it deletes anything). Each run: rescue condemned content
  that is live again; delete chunks left `deleting`; delete manifests condemned longer than the grace; mark chunks
  condemned longer than the grace `deleting`, wait 5 minutes, delete their S3 objects then rows; condemn unreferenced
  content stored before the grace window (`stored_at`). Uploads refuse `deleting` chunks and any call slower than
  `GarbageCollector.MaximumUploadTime` (2 min, below the 5-minute wait), and re-uploading condemned content makes it
  live again. Measured: the mark phase over 504,716 live files / 1,004,731 chunk refs took 4.8 s.
- `Files/ContentVerifier.cs` is `VertexServer verify [--deep] [--repair]`: the live set (`Files/LiveContent.cs`, the
  mark phase it shares with garbage collection, under the same advisory lock) against the content index and one
  bucket listing (`IContentStore.ListChunksAsync`), reporting missing, corrupt and about-to-be-deleted content down to
  branch and path. `--repair` deletes index rows of bad chunks and the manifests of their files, so re-submitting the
  same bytes heals them; it never deletes objects. It runs out of process, so it can't clear running instances'
  10-minute existence cache.
- `Storage/S3ContentStore.cs` stores content-addressed chunk bytes in S3 (and reads manifests written before the
  content index existed). Keep the server stateless: any instance must be able to serve any request.
- `Database/` holds PostgreSQL access (`PostgresDatabase`, `DapperContext`), the Redis-backed cache (`CacheContext`,
  `RedisSubscriber`) and the schema migrations. Redis is optional; without it the server uses a memory-only cache.
- Caching: simple reads go through `DapperContext` with a key from `CacheKeys` (memory, then Redis, then PostgreSQL),
  and every write invalidates the keys it makes stale: `ExecuteAsync(..., invalidate)`, or `InvalidateAsync` after a
  transaction commits. Null results are cached too, so creating a row must invalidate its lookup keys. Values that
  many writes affect (lists, access levels) go under a generation key (`GenerationAsync`/`BumpAsync`). Cache a read
  when it is read far more than written and every write can invalidate it. Never cache reads that make a security
  decision (credentials, password hashes, the active-admin count) or reads inside a transaction that needs a
  snapshot. Monotonic counters (event seq, head revision) live in Redis with `SetMaxAsync`, so a slow reader can't
  write an older value back. Keys are case-sensitive: lowercase only names the database compares ignoring case.
  Cached values are serialized with Newtonsoft.Json (`NewtonsoftCacheSerializerFactory`), like the REST API.
- The schema is one file, `Database/schema.sql`, embedded in the assembly. Every statement must be safe to re-run.
  `DatabaseMigrator` runs it before the server starts listening (or alone with `VertexServer migrate`) whenever its
  SHA-256 differs from the last one recorded in `public.schema_migrations` (DbUp's old table plus a `hash` column), in
  one transaction, under a PostgreSQL advisory lock so concurrent instances don't race. There are no per-release
  migration files. CI (`.github/scripts/check-migrations.sh`) upgrades a database made by the last release's image,
  diffs it against a fresh one, and re-runs the file. Timestamps are `BIGINT` Unix milliseconds.
- Multi-step writes, such as creating a project together with its default branch, run in one transaction.
- Authentication (`Auth/`): opaque `vxp_` bearer tokens from `POST /api/v1/auth/login`, stored as SHA-256 in
  `auth.tokens`. `TokenAuthenticationHandler` resolves them through the cache, so authenticated calls don't hit
  PostgreSQL. A fallback policy requires a logged-in user on every endpoint, REST and gRPC; opt out only with
  `[AllowAnonymous]`. Read the caller with `User.GetUserId()` and `User.IsServerAdmin()` (`VertexClaims`).
  `LoginThrottle` limits failed logins per username and per client address, with counters in Redis so the limits
  hold across instances. The client address comes from `X-Forwarded-For` only for trusted proxies (loopback and
  `VX_TRUSTED_PROXIES`).
  The browser logs in through `Web/WebSessionController` (`LoginService`, shared with `AuthController`), which keeps
  the token in the HttpOnly `vx_session` cookie (`WebSession`). The handler accepts that cookie only on requests that
  also carry the `X-Vertex-Client` header, which other sites can't send without a CORS preflight; never add a CORS
  policy that would allow it.
- Permissions (`Access/AccessService`): fixed levels (read, write, manage) granted per project to users or groups,
  and a server-admin flag (`AccessLevel.Admin`, never granted). No custom roles and no default access. Check
  project-level actions against `Manage`, not `Admin`. Check with
  `AccessService.CheckAsync(User, projectId, level)` and return its status and message when denied. Anything that
  changes grants, group membership or admin flags must invalidate the access cache (`InvalidateAllAsync`).
- Users are never deleted, only disabled (or anonymized in place for an erasure request), because history refers to
  them. Foreign keys to `auth.users` from history or ownership use `ON DELETE RESTRICT`.
- The `Development` environment enables Swagger and gRPC reflection.

Build: `dotnet build Vertex.Server/Vertex.Server.csproj` from the repository root (this also builds `Vertex.Web`).
Run it locally against `docker compose up -d postgres redis seaweedfs`, with the variables in
`Properties/launchSettings.json` (git-ignored), and exercise changes with `vx` commands. Use
`docker compose up -d --build` to test the containerized server.
