# Mirroring to git and Perforce

VertexMirror keeps one Vertex branch in step with a git repository and/or a Perforce depot path, in both directions.
It runs as a service next to the server: in a container, as a systemd unit or as a Windows Service.

- **Vertex to git/Perforce.** Every revision becomes one commit (or changelist) within seconds. The server pushes new
  revisions to the mirror as events, so nothing polls Vertex. Commits are authored by the revision's submitter at its
  time and carry a `Vertex-Revision: N` trailer.
- **git/Perforce to Vertex.** Vertex is the source of truth. On GitHub, contributors' pull requests are *landed* by the
  mirror, and nobody pushes to the mirrored branch directly (see [Pull requests](#pull-requests-on-github)).
  Anything that does land on the mirrored branch or depot path (a direct push, a Perforce submit) becomes one Vertex
  revision, made against the files it was based on.
- **Import.** A mirror into an empty Vertex branch first imports the whole history, one revision per commit or
  changelist. This is how an existing git or Perforce project moves into Vertex.

The mirror keeps no state of its own. Trailers on both sides (`Vertex-Revision`, `Git-Commit`, `Perforce-Change`,
`GitHub-Pull-Request`) record how far it got, so it can be restarted, moved or rebuilt at any time and carries on
where it stopped.

## Setting it up

### 1. A service account in Vertex

The mirror logs in with a service account: a login for a program, with a token that doesn't expire and doesn't belong
to a person. A server admin makes one:

```sh
vx service create vertex-mirror
vx access grant vertex-mirror write --project MyGame
```

The first command prints the token once. Keep it for `VX_MIRROR_TOKEN`. See [`vx service`](#vx-service)
for listing, rotating and revoking tokens.

The project must exist (`vx init --project MyGame` in an empty folder). The branch is created if it's missing and
the account has manage access; otherwise create it first.

#### vx service

Service accounts are logins for programs (the mirror, build scripts). They have no password, can't be made admins,
and their tokens don't expire; access is granted like any user's, with `vx access grant`. All `vx service` commands
need a server admin.

| Command                                  | Description                                                                 |
|------------------------------------------|-----------------------------------------------------------------------------|
| `vx service create <name>`               | Creates the account and its first token, printed once.                     |
| `vx service list`                        | Lists service accounts and their tokens (id, label, created, last used).   |
| `vx service token <name>`                | Makes another token, e.g. to rotate one: switch the service over, then revoke the old one. |
| `vx service revoke <name> [--token <id>]`| Revokes one token, or every token of the account.                           |

| Parameter        | Short hand | Type   | Required | Description                                              |
|------------------|------------|--------|----------|----------------------------------------------------------|
| `<name>`         |            | string | Yes      | The account's name.                                      |
| `--display-name` |            | string | No       | `create`: the name shown in history. Defaults to `<name>`. |
| `--label`        |            | string | No       | `create`, `token`: a label for the token, e.g. the machine it's on. Defaults to `default`. |
| `--token`        |            | guid   | No       | `revoke`: the token to revoke (from `vx service list`). Without it, all of them. |

### 2. A dedicated identity on the git side

**GitHub: a GitHub App.** The mirror pushes, comments and labels as the App's bot (for example `vertex[bot]`), never
as a person's account.

1. Create the App: your organization's (or your account's) *Settings → Developer settings → GitHub Apps → New GitHub
   App*. Name it (for example "Vertex"), and turn off *Webhook → Active*; the mirror doesn't need webhooks.
2. *Repository permissions*: **Contents** read and write, **Pull requests** read and write, **Issues** read and write
   (comments and labels), **Metadata** read-only.
3. Create it, note the **App ID**, and under *Private keys* generate a key. That downloads a `.pem` file.
4. *Install App* on the repository to mirror.
5. Protect the mirrored branch so only the App can write to it: *Settings → Branches* (or *Rules*), restrict pushes
   to the App. Contributors then work through pull requests, which the mirror lands. This is what keeps Vertex the
   single source of truth.
6. Create the land label in the repository (default `vertex: land`).

Set `VX_MIRROR_GITHUB_APP_ID` to the App ID and `VX_MIRROR_GITHUB_APP_KEY` to the path of the `.pem` file.

**Other git hosts** (GitLab, Gitea, Bitbucket, a bare repository): use a dedicated account's or project's access token
with `VX_MIRROR_GIT_TOKEN` (and `VX_MIRROR_GIT_USERNAME` if the host needs a specific one; GitLab uses `oauth2`), or
an SSH key and an `ssh://`/`git@` address. Set `VX_MIRROR_GIT_COMMITTER` to the identity commits should show.

**Perforce**: a dedicated Perforce user with write access to the depot path. The mirror makes and owns a client
workspace named `vx-mirror-<project>-<branch>`; don't use it for anything else.

### 3. Run the mirror

**Docker Compose** (next to the server in [docker-compose.yml](../../docker-compose.yml)): put the settings in `.env`,
the GitHub App key in `mirror-secrets/github-app.pem` (both git-ignored), then:

```sh
docker compose --profile mirror up -d --build
docker compose logs -f mirror
```

**Docker** on its own:

```sh
docker build -f Vertex.Mirror/Dockerfile -t vertex-mirror .
docker run -d --name vertex-mirror --restart unless-stopped \
  -e VX_MIRROR_SERVER=https://vertex.example.com -e VX_MIRROR_TOKEN=vxt_... -e VX_MIRROR_PROJECT=MyGame \
  -e VX_MIRROR_GIT_URL=https://github.com/studio/my-game.git \
  -e VX_MIRROR_GITHUB_APP_ID=123456 -e VX_MIRROR_GITHUB_APP_KEY=/secrets/github-app.pem \
  -v /srv/vertex-mirror/github-app.pem:/secrets/github-app.pem:ro -v vertex-mirror:/var/lib/vertex-mirror \
  vertex-mirror
```

The image runs as a non-root user (uid 1654). Keep the work folder in a named volume as above; if you bind-mount a
host folder instead, give it to that user first (`sudo chown -R 1654:1654 /srv/vertex-mirror/work`).

The image includes git. The Perforce command-line client is proprietary, so it isn't in the image: build with
`--build-arg P4=1` (installs it from Perforce's package repository), or mount a `p4` binary at `/usr/local/bin/p4`.

**systemd**: publish (`dotnet publish Vertex.Mirror -c Release -r linux-x64 -o /opt/vertex-mirror`), put the settings
in `/etc/vertex-mirror/mirror.env` (readable only by root and the mirror's user), and install
[vertex-mirror.service](../../Vertex.Mirror/vertex-mirror.service):

```sh
sudo useradd --system --home /var/lib/vertex-mirror vertex-mirror
sudo cp Vertex.Mirror/vertex-mirror.service /etc/systemd/system/
sudo systemctl enable --now vertex-mirror
journalctl -u vertex-mirror -f
```

**Windows Service**: publish (`dotnet publish Vertex.Mirror -c Release -r win-x64 -o "C:\Program Files\VertexMirror"`),
copy `mirror.env.example` to `mirror.env` in that folder and fill it in, then from an elevated prompt:

```bat
sc.exe create VertexMirror binPath= "C:\Program Files\VertexMirror\VertexMirror.exe" start= delayed-auto
sc.exe start VertexMirror
```

The service logs to `%ProgramData%\VertexMirror\logs`. git (and p4, for Perforce) must be installed for the
account the service runs as.

Running `VertexMirror` from a terminal works too, with the settings in the environment or in `mirror.env`.

## Settings

Settings come from `VX_MIRROR_*` environment variables, or from a `mirror.env` file next to the executable (one
`NAME=value` per line). A variable set in the environment wins over the file. A missing or invalid setting stops the
mirror at start with a message naming it.

| Variable                      | Default                                          | Description                                                                                  |
|-------------------------------|--------------------------------------------------|----------------------------------------------------------------------------------------------|
| `VX_MIRROR_SERVER`            | required                                         | The Vertex server, e.g. `https://vertex.example.com`. No default, so nothing is written to a server by accident. |
| `VX_MIRROR_TOKEN`             | required                                         | The service account's token (`vx service create`).                                          |
| `VX_MIRROR_PROJECT`           | required                                         | The Vertex project.                                                                          |
| `VX_MIRROR_BRANCH`            | `main`                                           | The Vertex branch.                                                                           |
| `VX_MIRROR_WORK`              | `/var/lib/vertex-mirror`, `%ProgramData%\VertexMirror` | The clone, the Perforce workspace and file caches. Keep it across restarts so a restart doesn't clone again. One mirror per folder. |
| `VX_MIRROR_POLL`              | `1m`                                             | How often git, Perforce and GitHub are checked. Vertex revisions arrive as events instead.   |
| `VX_MIRROR_VERIFY`            | `6h`                                             | How often every file on each side is compared with Vertex (see [Checks](#checks)).           |
| `VX_MIRROR_GIT_URL`           |                                                  | The git repository (https, ssh, or a path).                                                  |
| `VX_MIRROR_GIT_BRANCH`        | the Vertex branch's name                         | The git branch.                                                                              |
| `VX_MIRROR_GITHUB_APP_ID`     |                                                  | The GitHub App's ID. With the key, git logs in as the App and pull requests can be landed.   |
| `VX_MIRROR_GITHUB_APP_KEY`    |                                                  | Path to the GitHub App's private key (`.pem`).                                               |
| `VX_MIRROR_GITHUB_LAND_LABEL` | `vertex: land`                                   | The label that lands a pull request.                                                         |
| `VX_MIRROR_GITHUB_API`        | `https://api.github.com`                         | The API address, for GitHub Enterprise Server (`https://github.example.com/api/v3`).         |
| `VX_MIRROR_GIT_TOKEN`         |                                                  | An HTTPS access token for other git hosts (instead of the GitHub App).                       |
| `VX_MIRROR_GIT_USERNAME`      | `x-access-token`                                 | The user name sent with `VX_MIRROR_GIT_TOKEN`.                                               |
| `VX_MIRROR_GIT_COMMITTER`     | the App's bot, else `Vertex <vertex@<server host>>` | The committer of mirrored commits, as `Name <email>`.                                     |
| `VX_MIRROR_P4_PATH`           |                                                  | The Perforce depot path, e.g. `//depot/my-game/...`.                                        |
| `VX_MIRROR_P4_PORT`           | p4's own setting                                 | The Perforce server (P4PORT). An `ssl:` server is trusted on first use.                      |
| `VX_MIRROR_P4_USER`           | p4's own setting                                 | The Perforce user.                                                                           |
| `VX_MIRROR_P4_PASSWORD`       |                                                  | Its password; the mirror logs in with it at start (tickets are kept in the work folder).     |

At least one of `VX_MIRROR_GIT_URL` and `VX_MIRROR_P4_PATH` is required. With both, each is mirrored with Vertex
independently, so a change from either one reaches the other through Vertex.

## How the two directions meet

Vertex is the source of truth. A change from the other side is submitted to Vertex against the files it was based on,
exactly like a `vx submit`. A file that was also changed in Vertex since then, or is locked in Vertex by someone, keeps
Vertex's version: the mirror commits Vertex's version back to the other side ("Keep Vertex's version of ...") and logs
a warning naming the file and why. The rest of the change still goes in. Nothing in Vertex is ever overwritten.

On GitHub, protecting the branch so only the App can push means this never comes up: every outside change arrives as
a pull request, and a pull request that conflicts is refused as a whole instead of losing anything.

The mirror only adds to history. If the other side's history is rewritten (a force push), it stops with a message;
mirror into a new branch, or put the history back.

### Pull requests on GitHub

This works like Perforce's Git Fusion: only Vertex writes the mirrored branch, and outside changes go through it.

1. A contributor opens a pull request against the mirrored branch.
2. A maintainer reviews it and adds the land label (`vertex: land`).
3. Within a minute (`VX_MIRROR_POLL`), the mirror submits the pull request's changes to Vertex as one revision, made
   against the files where the pull request's branch started. It's all or nothing:
   - Files changed in Vertex since then, or locked in Vertex, refuse the whole pull request. The mirror comments with
     the files and why, and removes the label. The contributor updates the branch (`git pull --rebase origin main`)
     and a maintainer adds the label again.
   - Drafts, paths Vertex can't hold and pull requests with no changes are refused the same way.
4. The revision comes back to GitHub as a merge commit whose second parent is the pull request's head, authored by the
   contributor. GitHub shows the pull request as merged, the contributor's commits stay in history, and the mirror
   comments with the revision number.

The revision's message is the pull request's title (with `(#N)`) and description, the author, and a
`GitHub-Pull-Request: N@<head sha>` trailer.

## Importing a project

Point a mirror at an empty Vertex branch and a repository (or depot path) with history. The mirror replays the whole
history first, one revision per commit on the branch's first-parent line (a merge is one revision) or per changelist.
Each revision's message is the original message plus `Authored by <author> at <time> UTC.` and a `Git-Commit: <sha>`
or `Perforce-Change: <n>` trailer; the revisions are submitted by the service account. Progress is logged every
10 seconds for long steps. A restart continues after the last imported change. When it's done, the mirror carries on
in both directions.

If both sides have history and neither came from the other, the mirror stops with a message: use an empty Vertex
branch (to import) or an empty repository (to export Vertex's history).

## Checks

After an import, and then every `VX_MIRROR_VERIFY` while nothing else is happening, the mirror compares every file on
each side with Vertex (paths and content ids; the files' hashes are cached, so only changed files are read). Any
difference is logged as a warning, and Vertex's version is committed to that side. Paths one side can't hold are
skipped and logged once: git's `.git` folder, names with `...` in Perforce, and paths Vertex can't hold.

## Making Vertex develop itself

How the Vertex project moves from GitHub into Vertex, with GitHub kept as its public mirror:

1. On the Vertex server: `vx service create vertex-mirror`, then `vx init --project Vertex` in an empty folder and
   `vx access grant vertex-mirror write --project Vertex`.
2. Create the "Vertex" GitHub App, install it on the repository, and save its key (see above).
3. Start the mirror with `VX_MIRROR_PROJECT=Vertex`, `VX_MIRROR_GIT_URL=https://github.com/<owner>/Vertex.git` and the
   App's settings. It imports the repository's history into Vertex.
4. Protect `main` on GitHub so only the App can push.
5. Work in Vertex. Every `vx submit` shows up on GitHub within seconds, and contributors' pull requests land through
   the label.
