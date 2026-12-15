# Contributing to Vertex

Thanks for your interest in Vertex! You can help by reporting bugs, suggesting ideas, improving docs and writing code.
Everyone who takes part agrees to the [Code of Conduct](CODE_OF_CONDUCT.md).

Vertex is pre-alpha and moves fast, so **open an issue before starting anything large.** That way we can agree on the
approach before you spend time on it.

## What we care about

These priorities decide most design questions, so keep them in mind for any change:

1. **Ease of use comes first.** Vertex should never fight its user. Commands do the obvious thing without flags, work
   on the current folder, can be run again safely, and when something goes wrong, the error says exactly which command
   fixes it.
2. **Performance is a requirement, not a later optimization.** Prefer designs that skip work entirely, such as stat
   caches over re-hashing, dedup over re-uploading, and one directory listing over a call per file. Test with realistic
   sizes (100,000+ files, multi-gigabyte assets) and include numbers in your PR.
3. **Perforce's model, git's feel.** History is central and linear and lives on the server; workspaces hold files,
   not history. The server is stateless and scales out.

## AI-Assisted Contributions Policy

Vertex welcomes contributions developed with the assistance of artificial intelligence (AI) tools, including GitHub Copilot, ChatGPT, Claude, and similar technologies. However, AI-generated code must meet the same quality, security, and maintainability standards as human-written code.

**AI is a development tool, not a substitute for understanding your contributions.**

### Guidelines

1. **Understand Your Code**
   - Contributors must understand and be able to explain all code they submit, regardless of whether AI was involved.
   - Do not submit AI-generated code without reviewing its implementation, behavior, and potential consequences.
   - Contributors are responsible for identifying and correcting errors, vulnerabilities, and inefficient implementations.

2. **Maintain Code Quality**
   - AI-assisted contributions must follow Vertex's existing architecture, coding conventions, and development practices.
   - Avoid unnecessary abstractions, excessive dependencies, duplicated functionality, and overly complex solutions.
   - All contributions should be tested where applicable, particularly changes involving source control, data integrity, authentication, or storage.

3. **Security and Data Integrity**
   - Never submit secrets, credentials, proprietary information, or sensitive data to external AI services without proper authorization.
   - Carefully review AI-generated code for security vulnerabilities, concurrency issues, data corruption risks, and unsafe file operations.
   - Changes involving file synchronization, revision history, content-addressable storage, or permissions require particular attention.

4. **Transparency**
   - Disclose substantial AI involvement in your pull request description.
   - Briefly explain how AI was used, such as generating an initial implementation, refactoring existing code, or creating tests.
   - Minor assistance, such as autocomplete, formatting, grammar corrections, or documentation suggestions, does not require disclosure.

5. **Licensing and Intellectual Property**
   - Contributors must ensure their submissions are legally compatible with Vertex's **GNU Affero General Public License v3.0 (AGPL-3.0)**.
   - Do not submit AI-generated content that reproduces copyrighted, proprietary, or restrictively licensed material without appropriate permission.
   - Contributors remain responsible for ensuring they have the necessary rights to contribute their work.

6. **Pull Request Responsibility**
   - Every pull request must have a human contributor who takes responsibility for the submitted changes.
   - Contributors must be able to answer questions, address review feedback, and maintain or revise their implementations when necessary.
   - Large, unreviewed AI-generated pull requests may be rejected, especially when they introduce unnecessary complexity or lack meaningful testing.

### Unacceptable Contributions

The following are not acceptable:

- Submitting AI-generated code without understanding how it works.
- Using AI to generate large amounts of unrelated or unnecessary code.
- Submitting fabricated tests, benchmarks, documentation, or performance claims.
- Introducing dependencies or architectural changes without a clear technical justification.
- Submitting code copied from incompatible or unauthorized sources.
- Using AI to bypass security checks, contribution requirements, or code review.
- Repeatedly submitting low-effort, AI-generated pull requests without addressing feedback.

### Maintainer Discretion

Vertex maintainers reserve the right to request additional explanations, tests, or revisions for AI-assisted contributions.

Contributions may be declined when they do not meet the project's quality, security, licensing, or maintainability standards, regardless of whether AI was used.

**Our position is simple: AI-assisted contributions are welcome. Unreviewed, untested, or poorly understood contributions are not.**

## Reporting bugs and requesting features

- **Bugs:** open an issue using the bug report template. Include your OS, the Vertex version (`vx info`), the exact
  command, and what you expected to happen. Run the command with `-log` for debug output.
- **Ideas:** open an issue using the feature request template. Describe the problem you're trying to solve before
  the solution.
- **Security vulnerabilities:** **don't** open a public issue. See [SECURITY.md](SECURITY.md).

## Development setup

You need:

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (pinned in `global.json`)
- [Node.js](https://nodejs.org/) 22 LTS or later. Building the server or desktop app also builds `Vertex.Web`.
- [Docker](https://docs.docker.com/get-docker/) for PostgreSQL, Redis and S3-compatible storage

```sh
git clone https://github.com/EntexInteractive/Vertex.git
cd Vertex
docker compose up -d postgres redis rustfs rustfs-init   # dependencies only
dotnet build Vertex.sln
```

To run the server from your IDE, set the environment variables listed in
[Configuration](docs/server/configuration.md) in
`Vertex.Server/Properties/launchSettings.json`, which is git-ignored. Use these values for the compose stack:

```text
VX_POSTGRES_CONNECTION = Host=127.0.0.1;Port=5432;Database=vertex;Username=vertex;Password=vertex
VX_REDIS_CONNECTION    = 127.0.0.1:6379
VX_S3_ENDPOINT         = http://127.0.0.1:9000
VX_S3_ACCESS_KEY       = vertexadmin
VX_S3_SECRET_KEY       = vertexadmin
ASPNETCORE_ENVIRONMENT = Development
```

To run the whole stack in containers instead, run `docker compose up -d --build`.

### Schema changes

The server creates and upgrades its database schema at startup from `Vertex.Server/Database/Migrations/`, all
pending migrations in one transaction: an upgrade either completes or changes nothing. There are two kinds of file:

- `next.sql`: the changes since the last release. **Every schema change goes here.** The server runs it again
  whenever its content changes, so your database (and the test server) pick up an edit on the next restart. That
  only works if every statement is safe to re-run: `CREATE TABLE IF NOT EXISTS`, `ALTER TABLE ... ADD COLUMN IF NOT
  EXISTS`, `DROP ... IF EXISTS`, updates guarded by a `WHERE` that matches nothing the second time.
- `NNNN_v<version>.sql` (`0001_initial.sql` for the first ones): what a release changed. Frozen: never edit one,
  because databases that already ran it won't run it again. CI fails a pull request that changes one.

Drop a column or table one release after the code stops using it, so the previous release still runs against the
new schema if a release has to be rolled back.

To upgrade a database without starting the server, for example ahead of a rollout, run `VertexServer migrate` with
the same `VX_POSTGRES_CONNECTION`.

Every pull request runs `.github/scripts/check-migrations.sh`: it creates a database with the last release's server
image, upgrades it with your migrations, and checks the result matches a fresh install and that every file runs a
second time without error. To run it locally (needs Docker):

```sh
dotnet build Vertex.Server
bash .github/scripts/check-migrations.sh "$(git describe --tags --abbrev=0 --match 'v[0-9]*')" dotnet run --no-build --no-launch-profile --project Vertex.Server -- migrate
```

### Releasing

If `next.sql` has changes, freeze them before the release, on a branch from `main`, and merge that through a pull
request:

```sh
scripts/freeze-migrations.sh 0.3.0   # renames next.sql to 0002_v0_3_0.sql and starts an empty next.sql
```

Then push `release/0.3.0` from `main`. The release workflow refuses a release whose `next.sql` still has changes.

### Project layout

| Project              | What lives there                                                   |
|----------------------|--------------------------------------------------------------------|
| `Vertex.Server`      | ASP.NET Core server, gRPC services, PostgreSQL, Redis, S3 storage. |
| `Vertex.Cli`         | The `vx` command line client (Spectre.Console).                    |
| `Vertex.Core`        | Shared models, gRPC client interfaces, chunking and compression.   |
| `Vertex.Core.Client` | Workspaces, the local SQLite index, scanning and ignore rules.     |
| `Vertex.Agent`       | Background device agent.                                           |
| `Vertex.Web`         | React + TypeScript + Vite web UI.                                  |
| `Vertex.Gui`         | Photino desktop app hosting the web UI.                            |

The gRPC contracts are `Vertex.Server/Protos/Files.proto` and `Events.proto`. The server and clients generate code
from them, so build the whole solution after changing one. [docs/internals/](docs/internals/architecture.md) explains
how the pieces fit together.

## Making changes

1. Create a branch from **`main`** named `feature/<name>` for new functionality or `patch/<name>` for fixes (e.g.
   `feature/vx-sync`, `patch/status-crash`). If you don't have write access, fork the repository first. `main` is
   protected: every change reaches it through a pull request, and nobody pushes to it directly.
2. Keep each pull request focused on one change. Separate refactors from behavior changes.
3. Follow the existing style:
    - C#: block-scoped namespaces, braces on new lines, `PascalCase` public members, `_camelCase` private fields,
      explicit types where the codebase uses them, and a `// Copyright 2026 Entex Interactive` header in new files.
    - TypeScript: run `npm run lint` in `Vertex.Web`.
    - The server reads configuration only from environment variables, in `ServerSettings.cs`. Add new settings there
      and document them in [docs/server/configuration.md](docs/server/configuration.md).
    - Call the server-side history unit a **revision**, never a "changeset", in code, CLI output and docs.
4. Make sure everything builds: `dotnet build Vertex.sln`, and for web changes, `npm run lint` and `npm run build` in
   `Vertex.Web`.
5. Run the commands you touched against a local server, and describe what you tested in the pull request.
   If the change affects users (a command, an option, a setting, a metric), update the matching page in
   [`docs/`](docs/README.md) in the same pull request.
6. Write commit messages in the imperative mood, with a short summary line (for example, "Add branch delete
   confirmation").

### Things that must never be committed

Passwords, connection strings with real credentials, API keys, TLS certificates and private keys, `.env` files, and
`launchSettings.json`. Configuration comes from environment variables. If you commit a secret by accident, tell us
right away so we can rotate it. Deleting the file in a later commit doesn't remove it from history.

## Licensing of contributions

Vertex is licensed under the [GNU AGPL-3.0](LICENSE). By submitting a contribution, you agree that it is licensed
under the same license (inbound = outbound), and that you have the right to submit it. There is no CLA to sign.
