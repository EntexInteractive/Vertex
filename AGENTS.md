# Vertex

Vertex is centralized source control for games and other big-file projects: Perforce's model (central linear
history, file locking, large binaries), git's ease of use (`vx init`, `vx status`, `vx submit`, a `.vx/` folder per
workspace, no client specs), and a stateless server that scales out (PostgreSQL metadata, Redis cache, S3 content).
The project is pre-alpha. Read README.md and the GitHub wiki for the user-facing picture (its `internals/` pages explain the inner systems) and
CONTRIBUTING.md for the workflow.

## Priorities

Weigh every change against these, in order:

1. **Ease of use.** Commands do the obvious thing without flags, operate on the current folder, are safe to re-run,
   and error messages name the exact command that fixes the problem. When a choice trades user friction for simpler
   code, pick less friction and say so.
2. **Performance.** Treat it as a requirement. Avoid work rather than speed it up: stat cache over re-hashing, chunk
   dedup over re-uploading, one directory listing over per-file calls, batched RPCs over chatty ones. Measure with
   realistic sizes (100,000+ files, multi-GB assets) and report the numbers.
3. **Centralized model.** Workspaces hold files, never history. History lives in PostgreSQL and S3 on the server.

## Layout

| Project              | Role                                                                                      |
|----------------------|-------------------------------------------------------------------------------------------|
| `Vertex.Server`      | ASP.NET Core server. REST controllers + gRPC services, PostgreSQL, Redis, S3 chunk store. |
| `Vertex.Cli`         | The `vx` client (Spectre.Console.Cli).                                                    |
| `Vertex.Core`        | Shared by all executables: models, client interfaces, chunking (FastCDC) and zstd codec.  |
| `Vertex.Workspaces`  | Client-side workspaces: `.vx/` config, SQLite index, scanner, `.vxignore` rules.          |
| `Vertex.Agent`       | Background device agent (Windows Service / systemd).                                      |
| `Vertex.Web`         | React + TypeScript + Vite UI, served by the server and embedded in the GUI.               |
| `Vertex.Gui`         | Photino desktop app: the web UI plus a local API for workspaces, logins and operations.   |
| `Vertex.Tests`       | `vx-bench`: load benchmarks that drive a real deployment through the client interfaces.    |
| `Vertex.Mirror`      | `VertexMirror`: hosted two-way mirror between a Vertex branch and git (GitHub App) / p4.   |

Each project has its own AGENTS.md with details. Read it before changing that project.

## Build and run

```sh
dotnet build Vertex.sln                                  # everything; also builds Vertex.Web via Vertex.React.targets
docker compose up -d --build                             # full local stack: server on http://127.0.0.1:5000
docker compose up -d postgres redis seaweedfs   # dependencies only, to run the server from an IDE
```

The SDK is .NET 10 (pinned in `global.json`). Building `Vertex.Gui` runs `npm ci` (only when
`package.json` or `package-lock.json` changed since the last install; delete `Vertex.Web/node_modules` to force one) and
`npm run build` in `Vertex.Web`, so Node.js must be installed; the server image builds the web UI itself. There are no unit tests yet: verify changes by
building and by running the affected `vx` commands against the local compose stack. For anything on a hot path, also
run `dotnet run -c Release --project Vertex.Tests -- all --profile smoke` against it (see `Vertex.Tests/AGENTS.md`).

## Cross-cutting rules

- **Terminology:** the server-side history unit is a **revision** (`#1234`), never a "changeset" or "commit", in code,
  tables, RPCs, CLI output and docs.
- **Wire protocol:** clients always use **gRPC-Web** (`BaseInterface` wraps `GrpcWebHandler`), because Cloudflare
  Tunnel strips HTTP/2 trailers. gRPC-Web can't stream client to server, so uploads are unary batches (`UploadChunks`,
  at most 4 MB raw per call; see `FileTransferLimits`). Don't add client-streaming RPCs.
- **Contracts** live in `Vertex.Server/Protos/`: `Files.proto` for files, revisions and locks, `Events.proto` for the
  project event stream, `Shelves.proto` for shelves, `Agents.proto` for build
  agents, `Builds.proto` for build logs. `Vertex.Core` generates both client and server code from them. After changing one, build the
  whole solution.
- **Events:** every state change other parts may react to (locks, revisions, later builds) appends a project event
  with `EventStore.AppendAsync` (or `CreateAppendCommand` in a batch) in the same transaction as the change, then calls `INotificationService.NotifyAsync`
  after commit. Clients get events pushed over `EventFeed.Subscribe`; server-side reactions (build triggers, plugins)
  are `IEventHandler`s. Don't add per-feature polling or journals. Server-wide live state that belongs to no project
  (build agents connecting, going busy) goes through `ServerEvents.PublishAsync` instead, which reaches every
  instance and admins' `EventFeed.SubscribeServer` streams but records nothing (subscribers reload on `Resync`).
- **Server config** comes only from `VX_*` environment variables, read and validated in
  `Vertex.Server/ServerSettings.cs`. Add new settings there and document them in the wiki's `server/configuration.md`.
- **Schema:** the whole schema is `Vertex.Server/Database/schema.sql`, and every schema change goes there, using
  statements that are safe to re-run (`CREATE ... IF NOT EXISTS`, `ADD COLUMN IF NOT EXISTS`, guarded updates): the
  server runs the file again at startup, in one transaction, whenever its content changes. Add a column to an existing
  table with `ALTER TABLE ... ADD COLUMN IF NOT EXISTS`, never inside its `CREATE TABLE` (existing databases skip
  that). There are no per-release migration files and no release step. Drop a column or table one release after the
  code stops using it, so a rollback to the previous release still works. Timestamps are `BIGINT` Unix milliseconds.
- **Docs:** user-facing documentation lives in the GitHub wiki, its own repository
  (`https://github.com/EntexInteractive/Vertex.wiki.git`, usually cloned next to this one as `Vertex.wiki`); README.md
  stays a short landing page. A change to a command, option, setting, metric or user-visible behavior updates the
  matching wiki page alongside it: `commands.md` (one section per command, in the existing Parameter / Short hand /
  Type / Required / Description table style), `server/configuration.md`, `server/monitoring.md`, or the relevant
  `internals/` page.
- **Secrets:** never commit credentials, connection strings with real passwords, certificates or keys.
  `launchSettings.json`, `.env` and `.vx/` are git-ignored on purpose. The values in `docker-compose.yml` and
  `.env.example` are throwaway development defaults.
- **Style:** C# uses block-scoped namespaces, braces on new lines, explicit types, `_camelCase` private fields and a
  `// Copyright 2026 Entex Interactive` header on every file. Match the surrounding code.
- **Branches:** `main` is protected; never commit or push to it directly. Do work on a branch from `main` named
  `feature/<name>` (new functionality) or `patch/<name>` (fixes), and merge it through a pull request into `main`.
  Dependabot opens its pull requests against `main` too.
- **License:** the project is AGPL-3.0. Don't add dependencies with incompatible licenses (e.g. proprietary or
  SSPL); MIT, BSD, Apache-2.0, LGPL and (A)GPL are fine.
