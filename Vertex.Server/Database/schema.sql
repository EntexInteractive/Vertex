-- The whole Vertex database schema. The server runs this file at startup whenever its content has changed since the
-- database last ran it (Database/DatabaseMigrator.cs), in one transaction, so a fresh database and an existing one
-- both end up with exactly this schema. Releases need no extra step.
--
-- Because it runs again on every change, every statement must be safe to re-run: CREATE ... IF NOT EXISTS,
-- ADD COLUMN IF NOT EXISTS, DROP ... IF EXISTS, guarded UPDATEs. To add a column to an existing table, append an
-- ALTER TABLE ... ADD COLUMN IF NOT EXISTS below its CREATE TABLE (or at the end), never a new line inside the
-- CREATE TABLE: existing databases skip a CREATE TABLE they already have. CI upgrades a database made by the last
-- release and checks it matches a fresh one, which catches that mistake. Drop a column or table one release after the
-- code stops using it, so the previous server version still works if a release is rolled back.
-- Timestamps are BIGINT Unix milliseconds.
--
-- Tables are created in dependency order (tokens and group members reference users, branches and access reference
-- projects).

-- Users, their login tokens, and groups. User and group names share one namespace (enforced by the server), so a
-- project grant can name either without saying which.
--
-- Users are never deleted, only disabled (or, for an erasure request, anonymized in place), because history refers to
-- them. References to auth.users from history and ownership use ON DELETE RESTRICT; only per-login data (tokens,
-- group membership) cascades.
CREATE SCHEMA IF NOT EXISTS auth;
CREATE TABLE IF NOT EXISTS auth.users
(
    id            UUID PRIMARY KEY,
    created_at    BIGINT       NOT NULL,
    username      VARCHAR(64)  NOT NULL,
    display_name  VARCHAR(255) NULL,
    email         VARCHAR(320) NULL,
    -- NULL for accounts that can't log in with a password (e.g. OIDC users, later).
    password_hash TEXT         NULL,
    is_admin      BOOLEAN      NOT NULL DEFAULT FALSE,
    disabled      BOOLEAN      NOT NULL DEFAULT FALSE,
    last_login_at BIGINT       NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_users_username ON auth.users (lower(username));

-- Login tokens. Only the SHA-256 of a token is stored. expires_at slides forward while the token is used.
CREATE TABLE IF NOT EXISTS auth.tokens
(
    id           UUID PRIMARY KEY,
    created_at   BIGINT       NOT NULL,
    user_id      UUID         NOT NULL,
    token_hash   BYTEA        NOT NULL,
    name         VARCHAR(255) NOT NULL,
    last_used_at BIGINT       NOT NULL,
    expires_at   BIGINT       NOT NULL,

    CONSTRAINT uq_tokens_hash UNIQUE (token_hash),
    CONSTRAINT fk_tokens_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_tokens_user_id ON auth.tokens (user_id);

CREATE TABLE IF NOT EXISTS auth.groups
(
    id         UUID PRIMARY KEY,
    created_at BIGINT      NOT NULL,
    name       VARCHAR(64) NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_groups_name ON auth.groups (lower(name));

CREATE TABLE IF NOT EXISTS auth.group_members
(
    group_id UUID NOT NULL,
    user_id  UUID NOT NULL,

    CONSTRAINT pk_group_members PRIMARY KEY (group_id, user_id),
    CONSTRAINT fk_group_members_group FOREIGN KEY (group_id) REFERENCES auth.groups (id) ON DELETE CASCADE,
    CONSTRAINT fk_group_members_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_group_members_user_id ON auth.group_members (user_id);


CREATE SCHEMA IF NOT EXISTS projects;
CREATE TABLE IF NOT EXISTS projects.projects
(
    id         UUID         PRIMARY KEY,
    created_at BIGINT       NOT NULL,
    name       VARCHAR(255) NOT NULL,
    owner_id   UUID         NOT NULL,

    CONSTRAINT uq_projects_name UNIQUE (name),
    CONSTRAINT fk_projects_owner FOREIGN KEY (owner_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_projects_owner_id ON projects.projects (owner_id);

-- Upgrades older databases: the unused permission column, and visibility, which grants replaced (see the end).
ALTER TABLE projects.projects DROP COLUMN IF EXISTS permission;

-- Project access grants. principal_id is a user (kind 0) or a group (kind 1); it has no foreign key because it can
-- point at either table, so the server deletes a principal's grants when it deletes the user or group.
-- level: 1 = read, 2 = write, 3 = manage. Server admins (4) come from auth.users.is_admin, never from a grant.
CREATE TABLE IF NOT EXISTS projects.access
(
    project_id     UUID     NOT NULL,
    principal_id   UUID     NOT NULL,
    principal_kind SMALLINT NOT NULL,
    level          SMALLINT NOT NULL,

    CONSTRAINT pk_access PRIMARY KEY (project_id, principal_id),
    CONSTRAINT fk_access_project FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE CASCADE,
    CONSTRAINT chk_access_kind CHECK (principal_kind IN (0, 1)),
    CONSTRAINT chk_access_level CHECK (level BETWEEN 1 AND 3)
);

CREATE INDEX IF NOT EXISTS idx_access_principal_id ON projects.access (principal_id);


CREATE SCHEMA IF NOT EXISTS branches;
CREATE TABLE IF NOT EXISTS branches.branches
(
    id         UUID         PRIMARY KEY,
    created_at BIGINT       NOT NULL,
    name       VARCHAR(255) NOT NULL,
    project_id UUID         NOT NULL,
    parent_id  UUID         NULL,

    CONSTRAINT uq_branches_project_name UNIQUE (project_id, name),
    CONSTRAINT uq_branches_id_project UNIQUE (id, project_id),
    CONSTRAINT fk_branches_project FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE CASCADE,
    CONSTRAINT fk_branches_parent FOREIGN KEY (parent_id, project_id) REFERENCES branches.branches (id, project_id) ON DELETE NO ACTION,
    CONSTRAINT chk_branches_not_self_parent CHECK (parent_id IS NULL OR parent_id <> id)
);

CREATE INDEX IF NOT EXISTS idx_branches_parent_id ON branches.branches (parent_id);

-- The branch created with the project (usually main). It can only be deleted while it's the project's last branch,
-- and deleting it deletes the project. No foreign key: the project row is written before its first branch, and
-- deleting the project removes its branches anyway. Existing projects get the oldest branch without a parent, or
-- failing that the oldest branch.
ALTER TABLE projects.projects ADD COLUMN IF NOT EXISTS default_branch_id UUID NULL;
UPDATE projects.projects p
SET default_branch_id = (SELECT b.id FROM branches.branches b WHERE b.project_id = p.id
                         ORDER BY (b.parent_id IS NULL) DESC, b.created_at LIMIT 1)
WHERE p.default_branch_id IS NULL
  AND EXISTS (SELECT 1 FROM branches.branches b WHERE b.project_id = p.id);


-- Requests used to be logged here, one row per request. Server metrics now come from OpenTelemetry (VX_METRICS_PORT).
DROP TABLE IF EXISTS diagnostics.requests;
DROP TABLE IF EXISTS diagnostics.reports;
DROP SCHEMA IF EXISTS diagnostics;


-- Revisions: the project's history. Until the first release, schema changes are appended here idempotently instead
-- of in new migration files; existing databases apply this file again by hand (see CONTRIBUTING.md).
--
-- Per-project counters, and the row every write to a project locks. revision_counter numbers revisions (#N) and
-- event_seq numbers events (events.events). A submit or lock change locks this row first, so writes to one project
-- run one at a time: checks against the branch head can't race, and event seqs have no gaps and commit in order.
-- They live in their own narrow table, not on projects.projects, because the row is rewritten on every write: kept
-- small with free space on its page, each update stays a cheap in-place (HOT) update and vacuum keeps up, and
-- foreign-key checks against projects.projects never wait on it.
CREATE TABLE IF NOT EXISTS projects.counters
(
    project_id       UUID   PRIMARY KEY,
    revision_counter BIGINT NOT NULL DEFAULT 0,
    event_seq        BIGINT NOT NULL DEFAULT 0,

    CONSTRAINT fk_counters_project FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE CASCADE
) WITH (fillfactor = 50, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000);

-- Upgrades databases that kept the counters (and lock_seq before them) on projects.projects.
INSERT INTO projects.counters (project_id) SELECT id FROM projects.projects ON CONFLICT (project_id) DO NOTHING;
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'projects' AND table_name = 'projects' AND column_name = 'revision_counter') THEN
        EXECUTE 'UPDATE projects.counters c SET revision_counter = GREATEST(c.revision_counter, p.revision_counter) FROM projects.projects p WHERE p.id = c.project_id';
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'projects' AND table_name = 'projects' AND column_name = 'event_seq') THEN
        EXECUTE 'UPDATE projects.counters c SET event_seq = GREATEST(c.event_seq, p.event_seq) FROM projects.projects p WHERE p.id = c.project_id';
    END IF;
END $$;
ALTER TABLE projects.projects DROP COLUMN IF EXISTS revision_counter;
ALTER TABLE projects.projects DROP COLUMN IF EXISTS event_seq;
ALTER TABLE projects.projects DROP COLUMN IF EXISTS lock_seq;

CREATE SCHEMA IF NOT EXISTS revisions;
CREATE TABLE IF NOT EXISTS revisions.revisions
(
    id         BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id UUID   NOT NULL,
    branch_id  UUID   NOT NULL,
    number     BIGINT NOT NULL,
    user_id    UUID   NOT NULL,
    message    TEXT   NOT NULL,
    created_at BIGINT NOT NULL,

    CONSTRAINT uq_revisions_project_number UNIQUE (project_id, number),
    CONSTRAINT fk_revisions_branch FOREIGN KEY (branch_id, project_id) REFERENCES branches.branches (id, project_id) ON DELETE CASCADE,
    CONSTRAINT fk_revisions_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_revisions_branch_number ON revisions.revisions (branch_id, number DESC);

-- What each revision changed. action: 0 = created, 1 = modified, 2 = deleted. file_id is NULL for deletions.
-- A rename is stored as a deletion plus a creation.
CREATE TABLE IF NOT EXISTS revisions.changes
(
    revision_id BIGINT   NOT NULL,
    path        TEXT     NOT NULL,
    action      SMALLINT NOT NULL,
    file_id     TEXT     NULL,

    CONSTRAINT pk_changes PRIMARY KEY (revision_id, path),
    CONSTRAINT fk_changes_revision FOREIGN KEY (revision_id) REFERENCES revisions.revisions (id) ON DELETE CASCADE,
    CONSTRAINT chk_changes_action CHECK (action BETWEEN 0 AND 2),
    CONSTRAINT chk_changes_file_id CHECK ((action = 2) = (file_id IS NULL))
);

-- A path's history by its key, so a merge finds a file's state at its base with a lookup per differing path
-- instead of reading every change the base branch ever made.
CREATE INDEX IF NOT EXISTS idx_changes_path_key ON revisions.changes (lower(path), revision_id);

-- The current content of every file on each branch, so sync and submit never replay history. path_key is
-- lower(path): game projects live on case-insensitive file systems, so two paths differing only in case are one file.
-- revision is the number of the revision that last changed the file, which sync uses to fetch only what's new.
CREATE TABLE IF NOT EXISTS revisions.head
(
    branch_id UUID   NOT NULL,
    path_key  TEXT   NOT NULL,
    path      TEXT   NOT NULL,
    file_id   TEXT   NOT NULL,
    revision  BIGINT NOT NULL,

    CONSTRAINT pk_head PRIMARY KEY (branch_id, path_key),
    CONSTRAINT fk_head_branch FOREIGN KEY (branch_id) REFERENCES branches.branches (id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_head_branch_revision ON revisions.head (branch_id, revision);


-- File locks. A file is locked on a branch by one user in one workspace from the moment their client sees it change
-- until it is submitted, reverted or changed back. Other clients make locked files read-only, and submit refuses
-- files locked by someone else. path_key is lower(path), like revisions.head.
CREATE SCHEMA IF NOT EXISTS locks;
CREATE TABLE IF NOT EXISTS locks.locks
(
    branch_id    UUID   NOT NULL,
    path_key     TEXT   NOT NULL,
    path         TEXT   NOT NULL,
    user_id      UUID   NOT NULL,
    workspace_id UUID   NOT NULL,
    -- The machine the workspace is on, so "locked by alice on DESKTOP-7" tells people where to look.
    host         TEXT   NOT NULL,
    created_at   BIGINT NOT NULL,

    CONSTRAINT pk_locks PRIMARY KEY (branch_id, path_key),
    CONSTRAINT fk_locks_branch FOREIGN KEY (branch_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_locks_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_locks_workspace ON locks.locks (workspace_id);

-- The lock-only journal was replaced by events.events.
DROP TABLE IF EXISTS locks.events;


-- Project events: everything that happens in a project (files locked, revisions submitted, later builds), so clients,
-- build triggers and plugins can follow along. Each event is written in the same transaction as the change it
-- describes, so an event exists exactly when the change committed. seq comes from projects.counters, bumped in that
-- transaction (which locks the project's counters row), so seqs have no gaps and commit in order: a reader resuming after seq N
-- can never skip one. One event per operation: locking 10,000 files is one event listing them. payload holds the
-- details as JSON, e.g. {"paths": [...], "reason": "submitted"} or {"revision": 42, "message": "...", "files": 3}.
-- Old events are pruned; a reader whose cursor is older reloads the state it needs instead.
CREATE SCHEMA IF NOT EXISTS events;
CREATE TABLE IF NOT EXISTS events.events
(
    project_id   UUID   NOT NULL,
    seq          BIGINT NOT NULL,
    type         TEXT   NOT NULL,
    branch_id    UUID   NULL,
    user_id      UUID   NOT NULL,
    workspace_id UUID   NULL,
    host         TEXT   NULL,
    payload      JSONB  NOT NULL,
    created_at   BIGINT NOT NULL,

    CONSTRAINT pk_events PRIMARY KEY (project_id, seq),
    CONSTRAINT fk_events_project FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_events_created_at ON events.events (created_at);

-- How far each server-side event handler (build triggers, plugins) got in each project, so every event is handled
-- even across restarts and by one instance at a time.
CREATE TABLE IF NOT EXISTS events.cursors
(
    handler    TEXT   NOT NULL,
    project_id UUID   NOT NULL,
    seq        BIGINT NOT NULL,

    CONSTRAINT pk_event_cursors PRIMARY KEY (handler, project_id),
    CONSTRAINT fk_event_cursors_project FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE CASCADE
);

-- The content index: which chunks and file manifests are stored. The bytes stay in S3 (chunks/ in the bucket); these
-- rows answer "is it already uploaded?" for a whole batch in one query, and record a batch of uploads in one commit,
-- instead of one S3 call (and one durable object write) per id. Everything here is immutable and content-addressed:
-- inserting a row twice is a no-op, and rows go away only through garbage collection (see below). Manifests written before this table existed are
-- still read from S3 (manifests/ in the bucket).
CREATE SCHEMA IF NOT EXISTS files;
CREATE TABLE IF NOT EXISTS files.chunks
(
    -- SHA-256 of the raw chunk bytes.
    id   BYTEA   PRIMARY KEY,
    -- Raw (uncompressed) size in bytes.
    size INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS files.manifests
(
    -- Lowercase hex file id (the hash over the chunk list), as revisions refer to it.
    file_id  TEXT   PRIMARY KEY,
    size     BIGINT NOT NULL,
    -- The FileManifest protobuf message (Files.proto).
    manifest BYTEA  NOT NULL
);

-- Garbage collection (Files/GarbageCollector.cs). Content no revision references is condemned by one run and deleted
-- by a later one, once it has stayed unreferenced for the grace period: live -> condemned -> deleting (chunks only:
-- their S3 objects are being deleted) -> gone. Condemned content counts as missing, so clients upload it again, and
-- that upload makes it live again. stored_at (Unix ms) is when a row was stored or made live again: content stored
-- within the grace period is never condemned, so a long submit's uploads are safe before its revision lands. Rows
-- from before this column read 0.
ALTER TABLE files.chunks ADD COLUMN IF NOT EXISTS stored_at BIGINT NOT NULL DEFAULT 0;
ALTER TABLE files.chunks ADD COLUMN IF NOT EXISTS condemned_at BIGINT NULL;
ALTER TABLE files.chunks ADD COLUMN IF NOT EXISTS deleting BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE files.manifests ADD COLUMN IF NOT EXISTS stored_at BIGINT NOT NULL DEFAULT 0;
ALTER TABLE files.manifests ADD COLUMN IF NOT EXISTS condemned_at BIGINT NULL;
CREATE INDEX IF NOT EXISTS idx_chunks_condemned ON files.chunks (condemned_at) WHERE condemned_at IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_manifests_condemned ON files.manifests (condemned_at) WHERE condemned_at IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_chunks_deleting ON files.chunks (id) WHERE deleting;

-- A run's mark phase: the file ids revisions reference and the chunks their manifests list. Emptied at the start of
-- every run; UNLOGGED because losing them in a crash only means the next run rebuilds them.
CREATE UNLOGGED TABLE IF NOT EXISTS files.gc_live_files
(
    file_id TEXT NOT NULL
);

CREATE UNLOGGED TABLE IF NOT EXISTS files.gc_live_chunks
(
    id BYTEA NOT NULL
);

-- One row per garbage collection run, for the schedule (the next run is due an interval after the last finished one)
-- and to see what runs did. freed_bytes is raw chunk size; S3 held the smaller zstd-compressed objects.
CREATE TABLE IF NOT EXISTS files.gc_runs
(
    id                  BIGSERIAL PRIMARY KEY,
    started_at          BIGINT NOT NULL,
    finished_at         BIGINT NULL,
    live_files          BIGINT NOT NULL DEFAULT 0,
    live_chunks         BIGINT NOT NULL DEFAULT 0,
    rescued             BIGINT NOT NULL DEFAULT 0,
    condemned_chunks    BIGINT NOT NULL DEFAULT 0,
    condemned_manifests BIGINT NOT NULL DEFAULT 0,
    deleted_chunks      BIGINT NOT NULL DEFAULT 0,
    deleted_manifests   BIGINT NOT NULL DEFAULT 0,
    freed_bytes         BIGINT NOT NULL DEFAULT 0,
    error               TEXT NULL
);

-- A branch made from a parent starts as a copy of the parent's files (its revisions.head rows) at the parent's head
-- revision, recorded here. Revisions up to it come from the parent's history (recursively); 0 means the branch
-- started empty.
ALTER TABLE branches.branches ADD COLUMN IF NOT EXISTS base_revision BIGINT NOT NULL DEFAULT 0;

-- Merges between a branch and its parent (vx merge, vx submit --merge-to): the source revision the target took in,
-- so the next merge between the two compares only what changed on the source since. target_revision is the revision
-- the merge wrote on the target, NULL when the target already had every change.
CREATE TABLE IF NOT EXISTS revisions.merges
(
    id               BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id       UUID   NOT NULL,
    source_branch_id UUID   NOT NULL,
    target_branch_id UUID   NOT NULL,
    source_revision  BIGINT NOT NULL,
    target_revision  BIGINT NULL,
    user_id          UUID   NOT NULL,
    created_at       BIGINT NOT NULL,

    CONSTRAINT fk_merges_source FOREIGN KEY (source_branch_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_merges_target FOREIGN KEY (target_branch_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_merges_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_merges_pair ON revisions.merges (source_branch_id, target_branch_id, id DESC);

-- The branch every revision on this one is merged into automatically (vx branch <name> --merge-to <target>), so fixes
-- flow forward along a chain such as release-1.0 -> release-2.0 -> main. NULL for none. A branch others merge into
-- can't be deleted until they stop.
ALTER TABLE branches.branches ADD COLUMN IF NOT EXISTS merge_to UUID NULL
    CONSTRAINT fk_branches_merge_to REFERENCES branches.branches (id) ON DELETE NO ACTION;

CREATE INDEX IF NOT EXISTS idx_branches_merge_to ON branches.branches (merge_to);

-- Merge-chain hops stopped by locks on the target (History/AutoMerger.cs): one row per source branch, written when its
-- hop is refused because the target has the files locked and deleted when a hop from it ends any other way. When locks
-- on the target are released, MergeChainRetryHandler runs the chain again from each source here, as the user whose
-- revision started it. Hops stopped by conflicts aren't kept: only settling them by hand moves them on.
CREATE TABLE IF NOT EXISTS branches.blocked_merges
(
    source_id    UUID   PRIMARY KEY,
    target_id    UUID   NOT NULL,
    user_id      UUID   NOT NULL,
    workspace_id UUID   NULL,
    host         TEXT   NULL,
    blocked_at   BIGINT NOT NULL,

    CONSTRAINT fk_blocked_merges_source FOREIGN KEY (source_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_blocked_merges_target FOREIGN KEY (target_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_blocked_merges_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_blocked_merges_target ON branches.blocked_merges (target_id);

-- Projects have no visibility: access comes only from grants (and the server-admin flag). Projects that were
-- 'internal' are no longer readable without a grant; grant read to a group where that's wanted.
ALTER TABLE projects.projects DROP COLUMN IF EXISTS visibility;

-- Upstreams: a branch can take its files from a branch of another project, the way a game takes a studio engine
-- (vx init --upstream UE5/release). The game's branch holds its own copy of the upstream's files (metadata only: content
-- is shared), takes new upstream revisions with vx merge upstream and sends its fixes back with vx merge --into upstream.
-- paths: what the upstream owns, the prefixes ('Engine/') or files a merge back up is limited to, so the game's own
-- files never go up; NULL means the upstream's current top-level folders and files. read_only: submits to those paths
-- are refused on this branch. A branch made from one inherits its upstreams. An upstream with downstreams can't be deleted.
CREATE TABLE IF NOT EXISTS branches.upstreams
(
    branch_id   UUID    NOT NULL,
    upstream_id UUID    NOT NULL,
    paths       TEXT[]  NULL,
    read_only   BOOLEAN NOT NULL DEFAULT FALSE,
    created_at  BIGINT  NOT NULL,

    CONSTRAINT pk_upstreams PRIMARY KEY (branch_id, upstream_id),
    CONSTRAINT fk_upstreams_branch FOREIGN KEY (branch_id) REFERENCES branches.branches (id) ON DELETE CASCADE,
    CONSTRAINT fk_upstreams_upstream FOREIGN KEY (upstream_id) REFERENCES branches.branches (id) ON DELETE NO ACTION,
    CONSTRAINT chk_upstreams_not_self CHECK (branch_id <> upstream_id)
);

CREATE INDEX IF NOT EXISTS idx_upstreams_upstream_id ON branches.upstreams (upstream_id);

-- Merges between a branch and its upstream (in either direction) also record the two revisions they leave in step:
-- upstream_revision, the upstream's state the downstream has taken in (the base of the next merge between them, read
-- from the upstream's history), and downstream_revision, the downstream's revision at that point (so a branch made
-- from the downstream at or after it inherits the same base). Both NULL for merges within a project.
ALTER TABLE revisions.merges ADD COLUMN IF NOT EXISTS upstream_revision BIGINT NULL;
ALTER TABLE revisions.merges ADD COLUMN IF NOT EXISTS downstream_revision BIGINT NULL;

-- Service accounts: users for programs such as vertex-mirror (vx service create <name>). They have no password, can't
-- be server admins, and get access through ordinary grants. Their tokens don't expire from disuse
-- (expires_when_idle = FALSE, expires_at = the largest BIGINT) and last until revoked; an older server reading such a
-- token just slides its expiry like any other.
ALTER TABLE auth.users ADD COLUMN IF NOT EXISTS is_service BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE auth.tokens ADD COLUMN IF NOT EXISTS expires_when_idle BOOLEAN NOT NULL DEFAULT TRUE;

-- The desktop app's branch graph lists a project's latest merges.
CREATE INDEX IF NOT EXISTS idx_merges_project ON revisions.merges (project_id, id DESC);

-- Shelves: uncommitted changes kept on the server (vx shelve), for handing work over, review and build preflights.
-- number is per project like a revision's, from projects.counters.shelf_counter, bumped under the counters row lock
-- with the shelf's event. A shelf belongs to the branch it was made on and goes with it; files counts shelves.files.
ALTER TABLE projects.counters ADD COLUMN IF NOT EXISTS shelf_counter BIGINT NOT NULL DEFAULT 0;

CREATE SCHEMA IF NOT EXISTS shelves;
CREATE TABLE IF NOT EXISTS shelves.shelves
(
    id           BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    project_id   UUID   NOT NULL,
    number       BIGINT NOT NULL,
    branch_id    UUID   NOT NULL,
    user_id      UUID   NOT NULL,
    workspace_id UUID   NOT NULL,
    host         TEXT   NOT NULL,
    message      TEXT   NULL,
    files        INT    NOT NULL,
    created_at   BIGINT NOT NULL,

    CONSTRAINT uq_shelves_project_number UNIQUE (project_id, number),
    CONSTRAINT fk_shelves_branch FOREIGN KEY (branch_id, project_id) REFERENCES branches.branches (id, project_id) ON DELETE CASCADE,
    CONSTRAINT fk_shelves_user FOREIGN KEY (user_id) REFERENCES auth.users (id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS idx_shelves_project_user ON shelves.shelves (project_id, user_id, number DESC);
CREATE INDEX IF NOT EXISTS idx_shelves_branch ON shelves.shelves (branch_id);
CREATE INDEX IF NOT EXISTS idx_shelves_user ON shelves.shelves (user_id);

-- What each shelf holds. action: 0 = created, 1 = modified, 2 = deleted, 3 = moved (from previous_path). base_file_id
-- is the content the change was made from (NULL for a new file), so unshelving can tell when a file moved on since;
-- file_id is the shelved content (NULL for a deletion). Shelved content stays live for garbage collection.
CREATE TABLE IF NOT EXISTS shelves.files
(
    shelf_id      BIGINT   NOT NULL,
    path_key      TEXT     NOT NULL,
    path          TEXT     NOT NULL,
    action        SMALLINT NOT NULL,
    previous_path TEXT     NULL,
    base_file_id  TEXT     NULL,
    file_id       TEXT     NULL,
    size          BIGINT   NOT NULL DEFAULT 0,

    CONSTRAINT pk_shelf_files PRIMARY KEY (shelf_id, path_key),
    CONSTRAINT fk_shelf_files_shelf FOREIGN KEY (shelf_id) REFERENCES shelves.shelves (id) ON DELETE CASCADE,
    CONSTRAINT chk_shelf_files_action CHECK (action BETWEEN 0 AND 3),
    CONSTRAINT chk_shelf_files_file_id CHECK ((action = 2) = (file_id IS NULL)),
    CONSTRAINT chk_shelf_files_previous_path CHECK ((action = 3) = (previous_path IS NOT NULL))
);

-- When a grant was given or last changed, and by whom (the Access tab shows both). NULL for grants from before.
-- granted_by has no foreign key: users are never deleted, and the column is only shown.
ALTER TABLE projects.access ADD COLUMN IF NOT EXISTS granted_at BIGINT NULL;
ALTER TABLE projects.access ADD COLUMN IF NOT EXISTS granted_by UUID NULL;

-- The branch graph counts a branch's own revisions (not merges); this finds the merge that wrote a revision.
CREATE INDEX IF NOT EXISTS idx_merges_target_revision ON revisions.merges (target_branch_id, target_revision);

-- Build agents (VertexAgent): machines that run jobs, shared by every project. Each logs in with its own token (vxa_...,
-- only its SHA-256 is kept), never a user's. 'vx agent add' makes only the token: the agent is named new-xxxxxx until it
-- first connects (connected_at IS NULL), and then takes its machine's host name. Its pools and machine columns are added
-- below. stream_id is its open Listen stream (NULL when none):
-- a newer stream replaces it, and the instance holding the old one closes that. An agent is online while stream_id is
-- set and last_seen_at is recent (instances write it once a minute for their agents, so a crashed instance's agents go
-- stale instead of staying online). created_by has no foreign key: it's only shown.
CREATE SCHEMA IF NOT EXISTS agents;
CREATE TABLE IF NOT EXISTS agents.agents
(
    id              UUID         PRIMARY KEY,
    name            VARCHAR(64)  NOT NULL,
    token_hash      BYTEA        NOT NULL,
    labels          TEXT[]       NOT NULL DEFAULT '{}',
    enabled         BOOLEAN      NOT NULL DEFAULT TRUE,
    created_by      UUID         NULL,
    created_at      BIGINT       NOT NULL,
    reported_labels TEXT[]       NOT NULL DEFAULT '{}',
    host            VARCHAR(255) NULL,
    os              VARCHAR(32)  NULL,
    arch            VARCHAR(32)  NULL,
    version         VARCHAR(64)  NULL,
    cores           INT          NULL,
    memory_bytes    BIGINT       NULL,
    stream_id       UUID         NULL,
    connected_at    BIGINT       NULL,
    disconnected_at BIGINT       NULL,
    last_seen_at    BIGINT       NULL
);

-- Pools replaced labels: one list jobs are matched against, which an agent starts with its OS and CPU type (set the first
-- time it reports its OS) and admins change with 'vx agent pool'. labels and reported_labels were copied into it once and
-- are no longer used; drop them in the next release. The machine columns below are what the agent reported when it last
-- connected (remote_address is where the server saw it connect from); disk_* also comes with every finished job.
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS pools TEXT[] NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS os_version VARCHAR(128) NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS cpu VARCHAR(128) NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS addresses TEXT[] NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS remote_address VARCHAR(64) NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS root VARCHAR(512) NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS disk_free_bytes BIGINT NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS disk_total_bytes BIGINT NULL;
ALTER TABLE agents.agents ADD COLUMN IF NOT EXISTS disk_checked_at BIGINT NULL;
UPDATE agents.agents SET pools = ARRAY(SELECT DISTINCT p FROM unnest(labels || reported_labels) AS p ORDER BY p) WHERE pools IS NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_agents_name ON agents.agents (lower(name));
CREATE UNIQUE INDEX IF NOT EXISTS uq_agents_token_hash ON agents.agents (token_hash);

-- Jobs for agents. Each belongs to a project and branch (its events go in that project's journal: job.created,
-- job.assigned, job.requeued, job.completed) and goes queued -> assigned -> running -> succeeded | failed, or back to
-- queued when its agent goes away first. requirements are pools the agent must be in, all of them. kind is 'test' until build
-- definitions exist. agent_name keeps who ran it after the agent is removed. created_by is who asked for it; agents'
-- events are recorded under that user, with the agent's name as the host.
CREATE TABLE IF NOT EXISTS agents.jobs
(
    id          UUID         PRIMARY KEY,
    number      BIGINT       GENERATED ALWAYS AS IDENTITY,
    project_id  UUID         NOT NULL,
    branch_id   UUID         NOT NULL,
    revision    BIGINT       NOT NULL DEFAULT 0,
    kind        VARCHAR(32)  NOT NULL,
    requirements TEXT[]      NOT NULL DEFAULT '{}',
    status      VARCHAR(16)  NOT NULL,
    agent_id    UUID         NULL,
    agent_name  VARCHAR(64)  NULL,
    message     TEXT         NULL,
    created_by  UUID         NOT NULL,
    created_at  BIGINT       NOT NULL,
    assigned_at BIGINT       NULL,
    started_at  BIGINT       NULL,
    finished_at BIGINT       NULL,

    CONSTRAINT uq_jobs_number UNIQUE (number),
    CONSTRAINT fk_jobs_branch FOREIGN KEY (branch_id, project_id) REFERENCES branches.branches (id, project_id) ON DELETE CASCADE,
    CONSTRAINT fk_jobs_agent FOREIGN KEY (agent_id) REFERENCES agents.agents (id) ON DELETE SET NULL,
    CONSTRAINT fk_jobs_user FOREIGN KEY (created_by) REFERENCES auth.users (id) ON DELETE RESTRICT,
    CONSTRAINT chk_jobs_status CHECK (status IN ('queued', 'assigned', 'running', 'succeeded', 'failed', 'cancelled'))
);

-- The dispatcher's two questions: what's waiting (oldest first), and what each agent holds.
CREATE INDEX IF NOT EXISTS idx_jobs_queued ON agents.jobs (created_at) WHERE status = 'queued';
CREATE INDEX IF NOT EXISTS idx_jobs_agent_active ON agents.jobs (agent_id) WHERE status IN ('assigned', 'running');
CREATE INDEX IF NOT EXISTS idx_jobs_project ON agents.jobs (project_id, number DESC);

-- Builds: one run of a definition in .vertex/builds/ at a revision of a branch, made of jobs (agents.jobs.build_id).
-- definition is the file's id (its name without extension, lowercase), name its name: for people. trigger is 'submit'
-- (a revision on a branch the definition's on: submit: matches) or 'manual' ('vx build run'); a revision starts each
-- definition at most once (uq_builds_submit), so the trigger handler is safe to run twice. options are the values it ran
-- with. A build is 'running' until every job has finished, then succeeded, failed (any job failed) or cancelled.
-- created_by is who started it, or whose revision did.
CREATE TABLE IF NOT EXISTS agents.builds
(
    id          UUID         PRIMARY KEY,
    number      BIGINT       GENERATED ALWAYS AS IDENTITY,
    project_id  UUID         NOT NULL,
    branch_id   UUID         NOT NULL,
    revision    BIGINT       NOT NULL,
    definition  VARCHAR(128) NOT NULL,
    name        VARCHAR(255) NOT NULL,
    trigger     VARCHAR(16)  NOT NULL,
    options     JSONB        NOT NULL DEFAULT '{}',
    status      VARCHAR(16)  NOT NULL,
    message     TEXT         NULL,
    created_by  UUID         NOT NULL,
    created_at  BIGINT       NOT NULL,
    finished_at BIGINT       NULL,

    CONSTRAINT uq_builds_number UNIQUE (number),
    CONSTRAINT fk_builds_branch FOREIGN KEY (branch_id, project_id) REFERENCES branches.branches (id, project_id) ON DELETE CASCADE,
    CONSTRAINT fk_builds_user FOREIGN KEY (created_by) REFERENCES auth.users (id) ON DELETE RESTRICT,
    CONSTRAINT chk_builds_status CHECK (status IN ('running', 'succeeded', 'failed', 'cancelled')),
    CONSTRAINT chk_builds_trigger CHECK (trigger IN ('submit', 'manual'))
);

CREATE INDEX IF NOT EXISTS idx_builds_project ON agents.builds (project_id, number DESC);
CREATE INDEX IF NOT EXISTS idx_builds_branch ON agents.builds (branch_id, number DESC);
CREATE UNIQUE INDEX IF NOT EXISTS uq_builds_submit ON agents.builds (branch_id, revision, definition) WHERE trigger = 'submit';

-- A build's jobs. job_key is the definition's job id (what needs: names; matrix jobs share it) and name the job's name
-- for people. A job with needs starts 'waiting' and is queued (or 'skipped', when its if: is false or a job it needs
-- failed) once every job it needs has finished. role is its agent role: the first agent given one of the role's jobs is
-- pinned to all of them (pinned_agent_id), so they run on one machine in one workspace; jobs of an agent that stops
-- responding are unpinned. spec is what the agent runs (Vertex.Core JobSpec, JSON). token_hash is the SHA-256 of the
-- job's vxj_ token, set while an agent has the job and cleared when it finishes or is requeued.
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS build_id UUID NULL REFERENCES agents.builds (id) ON DELETE CASCADE;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS job_key VARCHAR(128) NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS name VARCHAR(255) NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS role VARCHAR(64) NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS needs TEXT[] NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS condition TEXT NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS spec JSONB NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS pinned_agent_id UUID NULL REFERENCES agents.agents (id) ON DELETE SET NULL;
ALTER TABLE agents.jobs ADD COLUMN IF NOT EXISTS token_hash BYTEA NULL;

ALTER TABLE agents.jobs DROP CONSTRAINT IF EXISTS chk_jobs_status;
ALTER TABLE agents.jobs ADD CONSTRAINT chk_jobs_status
    CHECK (status IN ('waiting', 'queued', 'assigned', 'running', 'succeeded', 'failed', 'cancelled', 'skipped'));

CREATE INDEX IF NOT EXISTS idx_jobs_build ON agents.jobs (build_id) WHERE build_id IS NOT NULL;
CREATE UNIQUE INDEX IF NOT EXISTS uq_jobs_token_hash ON agents.jobs (token_hash) WHERE token_hash IS NOT NULL;

-- Build definitions and the scripts kept with them (.vertex/builds/), so listing a branch's definitions on every
-- revision reads only those rows. The query repeats the predicate word for word.
CREATE INDEX IF NOT EXISTS idx_head_build_files ON revisions.head (branch_id) WHERE starts_with(path_key, '.vertex/builds/');

-- What jobs print (JobLogs). run_id is made by the agent each time it starts the job, so a requeued job's second try
-- replaces the log of its first. next_line is how many lines are stored; a batch is only taken when it starts there, which
-- makes appends safe to repeat. Lines come in blocks: small ones as the agent sends them, with their bytes in data (zstd),
-- which are then merged into blocks of about 1 MB kept in the chunk store (chunk_id). size counts uncompressed bytes,
-- inline_size those still in data. Garbage collection counts chunk_id as live.
CREATE TABLE IF NOT EXISTS agents.job_logs
(
    job_id      UUID    PRIMARY KEY REFERENCES agents.jobs (id) ON DELETE CASCADE,
    run_id      UUID    NOT NULL,
    next_line   BIGINT  NOT NULL DEFAULT 0,
    size        BIGINT  NOT NULL DEFAULT 0,
    inline_size BIGINT  NOT NULL DEFAULT 0,
    finished    BOOLEAN NOT NULL DEFAULT FALSE,
    created_at  BIGINT  NOT NULL
);

CREATE TABLE IF NOT EXISTS agents.job_log_blocks
(
    job_id     UUID    NOT NULL REFERENCES agents.job_logs (job_id) ON DELETE CASCADE,
    first_line BIGINT  NOT NULL,
    lines      INTEGER NOT NULL,
    size       INTEGER NOT NULL,
    data       BYTEA   NULL,
    chunk_id   BYTEA   NULL,

    PRIMARY KEY (job_id, first_line),
    CONSTRAINT chk_job_log_blocks_content CHECK ((data IS NULL) <> (chunk_id IS NULL))
);

-- The data is compressed already.
ALTER TABLE agents.job_log_blocks ALTER COLUMN data SET STORAGE EXTERNAL;

-- Logs with something left to merge (an agent that went away never does the last merge).
CREATE INDEX IF NOT EXISTS idx_job_logs_inline ON agents.job_logs (created_at) WHERE inline_size > 0;
