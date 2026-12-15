# Mirroring to git and Perforce

VertexMirror keeps Vertex branches in step with git repositories and/or Perforce depot paths, in both directions. One
mirror process handles every project listed in its `config.yml`. It runs as a service next to the server: in a
container, as a systemd unit or as a Windows Service.

- **Vertex to git/Perforce.** Every revision becomes one commit (or changelist) within seconds. The server pushes new
  revisions to the mirror as events, so nothing polls Vertex. Commits are authored by the revision's submitter at its
  time (with the git identity from [`authors`](#authors), when given) and carry a `Vertex-Revision: N` trailer.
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

The first command prints the token once. Keep it for `token` in the [config](#settings). See [`vx service`](#vx-service)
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
5. Protect the mirrored branch so only the App can write to it. With a ruleset (*Settings → Rules*), add the App to
   its bypass list with mode **Always**: the mirror pushes directly, and lands pull requests as merge commits, so
   "Require linear history" and "Require a pull request" must not apply to it. Contributors then work through pull
   requests, which the mirror lands. This is what keeps Vertex the single source of truth.
6. Create the land label in the repository (default `vertex: land`).

Put the `.pem` file in the mirror's root folder (for example `keys/github-app.pem`) and set `github.app_id` and
`github.app_key` in `config.yml`. One App serves every mirror whose repository is on GitHub.

**Other git hosts** (GitLab, Gitea, Bitbucket, a bare repository): use a dedicated account's or project's access token
with `git.token` (and `git.username` if the host needs a specific one; GitLab uses `oauth2`), or an SSH key and an
`ssh://`/`git@` address. Set `git.committer` to the identity commits should show.

**Perforce**: a dedicated Perforce user with write access to the depot path. The mirror makes and owns a client
workspace named `vx-mirror-<project>-<branch>`; don't use it for anything else.

### 3. Run the mirror

Everything the mirror needs lives in one **root folder**: `config.yml`, keys, and a work folder per mirror (clones,
the Perforce workspace and file caches, kept across restarts so a restart doesn't clone again). The root is
`/var/lib/vertex-mirror` on Linux and in the Docker image, `%ProgramData%\VertexMirror` on Windows, or the folder
given with `--root <folder>` (or the `VX_MIRROR_ROOT` environment variable). One mirror process per root.

On first start the mirror writes a commented starter `config.yml` there and waits. Fill it in (see
[Settings](#settings)) and save: the mirror starts within a few seconds. Later changes are picked up the same way,
without a restart. A broken edit is reported in the log, and the running mirrors keep going with the settings they
have.

**Docker Compose** (next to the server in [docker-compose.yml](../../docker-compose.yml)): the root is `./mirror` next
to the compose file (git-ignored). Use `server: http://vertex:8080` in its `config.yml`.

```sh
docker compose --profile mirror up -d --build    # writes mirror/config.yml to fill in
docker compose logs -f mirror
```

**Docker** on its own, with the root in a host folder:

```sh
docker build -f Vertex.Mirror/Dockerfile -t vertex-mirror .
sudo mkdir -p /srv/vertex-mirror && sudo chown -R 1654:1654 /srv/vertex-mirror
docker run -d --name vertex-mirror --restart unless-stopped -v /srv/vertex-mirror:/var/lib/vertex-mirror vertex-mirror
```

The image runs as a non-root user (uid 1654), so a bind-mounted root must belong to that user, as above. A named
volume works without that, but then `config.yml` is edited inside the volume.

The image includes git and OpenSSH (for [signed commits](#signed-commits)). The Perforce command-line client is
proprietary, so it isn't in the image: build with `--build-arg P4=1` (installs it from Perforce's package repository),
or mount a `p4` binary at `/usr/local/bin/p4`.

**systemd**: publish (`dotnet publish Vertex.Mirror -c Release -r linux-x64 -o /opt/vertex-mirror`) and install
[vertex-mirror.service](../../Vertex.Mirror/vertex-mirror.service). The root is `/var/lib/vertex-mirror`; keep
`config.yml` readable only by the mirror's user, because it holds the service token.

```sh
sudo useradd --system --home /var/lib/vertex-mirror vertex-mirror
sudo cp Vertex.Mirror/vertex-mirror.service /etc/systemd/system/
sudo systemctl enable --now vertex-mirror        # writes /var/lib/vertex-mirror/config.yml to fill in
journalctl -u vertex-mirror -f
```

**Windows Service**: publish (`dotnet publish Vertex.Mirror -c Release -r win-x64 -o "C:\Program Files\VertexMirror"`),
then from an elevated prompt:

```bat
sc.exe create VertexMirror binPath= "C:\Program Files\VertexMirror\VertexMirror.exe" start= delayed-auto
sc.exe start VertexMirror
```

The root is `%ProgramData%\VertexMirror`: fill in `config.yml` there. The service logs to its `logs` folder. git
(and p4, for Perforce) must be installed for the account the service runs as.

Running `VertexMirror --root <folder>` from a terminal works too.

## Settings

`config.yml` in the root folder. Settings at the top are shared by every mirror; a mirror can override `server`,
`token`, `poll`, `verify`, `github` and `authors` (its authors are added to the shared ones). Paths are relative to
the root folder. `${NAME}` in a value is replaced by the environment variable `NAME`, for secrets kept outside the file
(a variable that isn't set is an error). Unknown keys are errors, reported with their line, so a typo never goes
unnoticed.

```yaml
server: https://vertex.example.com
token: ${VERTEX_MIRROR_TOKEN}
github:
  app_id: 123456
  app_key: keys/github-app.pem
authors:
  jane: Jane Doe <12345+jane@users.noreply.github.com>
mirrors:
  - project: MyGame
    git:
      url: https://github.com/studio/my-game.git
      committer: Jane Doe <12345+jane@users.noreply.github.com>
      signing_key: keys/signing
  - project: Tools
    branch: dev
    p4:
      path: //depot/tools/...
      port: ssl:perforce.example.com:1666
      user: vertex-mirror
      password: ${P4_PASSWORD}
```

| Key                 | Default                                             | Description                                                                         |
|---------------------|-----------------------------------------------------|-------------------------------------------------------------------------------------|
| `server`            | required                                            | The Vertex server, e.g. `https://vertex.example.com`. No default, so nothing is written to a server by accident. |
| `token`             | required                                            | The service account's token (`vx service create`).                                 |
| `poll`              | `1m`                                                | How often git, Perforce and GitHub are checked. Vertex revisions arrive as events instead. |
| `verify`            | `6h`                                                | How often every file on each side is compared with Vertex (see [Checks](#checks)).  |
| `github.app_id`     |                                                     | The GitHub App's ID. With the key, git logs in as the App and pull requests can be landed. |
| `github.app_key`    |                                                     | Path to the GitHub App's private key (`.pem`).                                      |
| `github.land_label` | `vertex: land`                                      | The label that lands a pull request.                                                |
| `github.api`        | `https://api.github.com`                            | The API address, for GitHub Enterprise Server (`https://github.example.com/api/v3`). |
| `authors`           |                                                     | Vertex usernames to git authors, `username: Name <email>` (see [Authors](#authors)). |
| `mirrors`           | required                                            | The mirrors. Each has the keys below, and `git`, `p4` or both.                      |
| `project`           | required                                            | The Vertex project.                                                                 |
| `branch`            | `main`                                              | The Vertex branch.                                                                  |
| `git.url`           |                                                     | The git repository (https, ssh, or a path).                                         |
| `git.branch`        | the Vertex branch's name                            | The git branch.                                                                     |
| `git.token`         |                                                     | An HTTPS access token for other git hosts. A mirror with a token doesn't use the GitHub App. |
| `git.username`      | `x-access-token`                                    | The user name sent with `git.token`.                                                |
| `git.committer`     | the App's bot, else `Vertex <vertex@<server host>>` | The committer of mirrored commits, as `Name <email>`.                               |
| `git.signing_key`   |                                                     | An SSH private key that signs the mirror's commits; needs `git.committer` (see [Signed commits](#signed-commits)). |
| `p4.path`           |                                                     | The Perforce depot path, e.g. `//depot/my-game/...`.                               |
| `p4.port`           | p4's own setting                                    | The Perforce server (P4PORT). An `ssl:` server is trusted on first use.             |
| `p4.user`           | p4's own setting                                    | The Perforce user.                                                                  |
| `p4.password`       |                                                     | Its password; the mirror logs in with it at start (tickets are kept in the work folder). |

With both `git` and `p4`, each is mirrored with Vertex independently, so a change from either one reaches the other
through Vertex. Two mirrors of the same Vertex branch, or into the same git branch or depot path, are refused.

### Authors

A commit made from a Vertex revision is authored by the revision's submitter. Vertex doesn't know people's git
identities, so by default that's their Vertex display name and `<username>@<server host>`, which GitHub doesn't link
to anyone's account. List people under `authors` to use their git identity instead, with an email their GitHub
account has (the `users.noreply.github.com` address on *Settings → Emails* works):

```yaml
authors:
  jane: Jane Doe <12345+jane@users.noreply.github.com>
```

Commits already mirrored keep the author they have: the mirror only adds to history. Pull requests landed through
GitHub keep their contributor as the author either way.

### Signed commits

GitHub marks a commit **Verified** when it's signed with a key on the committer's account. The App's bot can't have
signing keys, so to sign, the mirror commits as an account that can: yours, or a machine user's.

1. In the root folder: `ssh-keygen -t ed25519 -N "" -C vertex-mirror -f keys/signing`. The key must have no
   passphrase and be readable only by the mirror's user (`chmod 600 keys/signing`).
2. On that GitHub account, *Settings → SSH and GPG keys → New SSH key*, key type **Signing key**, and paste
   `keys/signing.pub`.
3. In the mirror's `git:` section, set `committer` to that account's name and one of its emails, and
   `signing_key: keys/signing`.

The GitHub App still pushes and lands pull requests; only the commits' committer and signature change. A key the
mirror can't use (a passphrase, open permissions) is reported in the log with the fix.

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
3. Within a minute (`poll`), the mirror submits the pull request's changes to Vertex as one revision, made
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

After an import, and then every `verify` while nothing else is happening, the mirror compares every file on
each side with Vertex (paths and content ids; the files' hashes are cached, so only changed files are read). Any
difference is logged as a warning, and Vertex's version is committed to that side. Paths one side can't hold are
skipped and logged once: git's `.git` folder, names with `...` in Perforce, and paths Vertex can't hold.

## Making Vertex develop itself

How the Vertex project moves from GitHub into Vertex, with GitHub kept as its public mirror:

1. On the Vertex server: `vx service create vertex-mirror`, then `vx init --project Vertex` in an empty folder and
   `vx access grant vertex-mirror write --project Vertex`.
2. Create the "Vertex" GitHub App, install it on the repository, and save its key (see above).
3. Add a mirror with `project: Vertex` and `git: { url: https://github.com/<owner>/Vertex.git }` to the mirror's
   `config.yml`, with the App's settings. It imports the repository's history into Vertex.
4. Protect `main` on GitHub so only the App can push.
5. Work in Vertex. Every `vx submit` shows up on GitHub within seconds, and contributors' pull requests land through
   the label.
