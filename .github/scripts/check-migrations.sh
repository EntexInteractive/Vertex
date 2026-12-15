#!/usr/bin/env bash
# Copyright 2026 Entex Interactive
#
# Checks that upgrading from the last release gives the same schema as a fresh install, so a release can't leave a
# production database in a state nobody tested:
#
#   1. Released migrations (numbered files in the previous release) are unchanged.
#   2. The previous release's server image creates a database (and its admin account), then the current migrator
#      upgrades it. The current migrator also creates a fresh database. Both run twice, as a restart would.
#   3. The two schemas, compared as sorted catalog rows (schema-snapshot.sql), must match.
#   4. Every migration file runs a second time on the fresh database without error or change, as next.sql does on
#      every edit.
#
# Usage: .github/scripts/check-migrations.sh <previous-release-tag> <command that runs the current migrator...>
#   e.g. .github/scripts/check-migrations.sh v0.2.0-alpha.1 dotnet run -c Release --no-build --project Vertex.Server -- migrate
# The migrator command gets the database in VX_POSTGRES_CONNECTION. Needs Docker; runs Postgres on port 55432.

set -euo pipefail

tag="${1:?Usage: check-migrations.sh <previous-release-tag> <migrate command...>}"
shift
[[ $# -gt 0 ]] || { echo "Give the command that runs the current migrator after the tag." >&2; exit 1; }
migrate=("$@")

image="${VX_PREVIOUS_IMAGE:-ghcr.io/entexinteractive/vertex-server:${tag#v}}"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
dir="Vertex.Server/Database/Migrations"
work="$(mktemp -d)"
pg="vx-migrations-pg"
old="vx-migrations-old"
net="vx-migrations"

cleanup() { docker rm -f "$pg" "$old" > /dev/null 2>&1 || true; docker network rm "$net" > /dev/null 2>&1 || true; rm -rf "$work"; }
trap cleanup EXIT

connection() { echo "Host=127.0.0.1;Port=55432;Database=$1;Username=vertex;Password=vertex"; }
psql_in() { local db="$1"; shift; docker exec -i -e PGOPTIONS="-c client_min_messages=warning" "$pg" psql -h 127.0.0.1 -U vertex -d "$db" -X -q -v ON_ERROR_STOP=1 "$@"; }
snapshot() { psql_in "$1" -At < "$here/schema-snapshot.sql" > "$2"; }

echo "::group::Released migrations are unchanged since $tag"
changed=0
while read -r file; do
  [[ "$(basename "$file")" =~ ^[0-9]{4}_ ]] || continue
  if ! git -C "$root" diff --quiet "$tag" -- "$file"; then
    echo "::error file=$file::$file was released in $tag and has changed since. Released migrations are frozen: revert it and put the change in $dir/next.sql."
    changed=1
  fi
done < <(git -C "$root" ls-tree --name-only "$tag" -- "$dir/")
[[ $changed -eq 0 ]] || exit 1
echo "None changed."
echo "::endgroup::"

echo "::group::Start PostgreSQL"
docker network create "$net" > /dev/null
docker run -d --name "$pg" --network "$net" -e POSTGRES_USER=vertex -e POSTGRES_PASSWORD=vertex -e POSTGRES_DB=postgres -p 127.0.0.1:55432:5432 postgres:18-alpine > /dev/null
for _ in $(seq 1 60); do
  # Over TCP: while initializing, the image runs a temporary server on the socket only, then restarts.
  docker exec "$pg" pg_isready -h 127.0.0.1 -U vertex -d postgres > /dev/null 2>&1 && break
  sleep 1
done
psql_in postgres -c "CREATE DATABASE upgraded" -c "CREATE DATABASE fresh"
echo "::endgroup::"

echo "::group::Create a database with $image"
docker run -d --name "$old" --network "$net" \
  -e VX_POSTGRES_CONNECTION="Host=$pg;Port=5432;Database=upgraded;Username=vertex;Password=vertex" -e VX_REDIS_CONNECTION= \
  -e VX_HTTP_PORT=8080 -e VX_ADMIN_PASSWORD=vertexadmin "$image" > /dev/null
ready=0
for _ in $(seq 1 120); do
  # The server listens once its migrations are done.
  if docker logs "$old" 2>&1 | grep -q "Now listening on"; then ready=1; break; fi
  [[ "$(docker inspect -f '{{.State.Running}}' "$old")" == "true" ]] || break
  sleep 1
done
sleep 3   # let it create the admin account, so the upgrade runs over rows and not only empty tables
docker logs "$old" 2>&1 | tail -n 20
[[ $ready -eq 1 ]] || { echo "::error::The $tag server didn't start (logs above)."; exit 1; }
docker rm -f "$old" > /dev/null
echo "::endgroup::"

for db in upgraded fresh; do
  for run in first second; do
    echo "::group::Current migrator on $db ($run run)"
    VX_POSTGRES_CONNECTION="$(connection "$db")" "${migrate[@]}"
    echo "::endgroup::"
  done
done

snapshot upgraded "$work/upgraded.txt"
snapshot fresh "$work/fresh.txt"
if ! diff -u --label "fresh install" --label "upgraded from $tag" "$work/fresh.txt" "$work/upgraded.txt"; then
  echo "::error::Upgrading from $tag gives a different schema than a fresh install (diff above). Make $dir/next.sql bring existing databases to the same schema, e.g. ALTER TABLE ... ADD COLUMN IF NOT EXISTS rather than a column added to an existing CREATE TABLE."
  exit 1
fi
echo "Upgraded and fresh schemas match ($(wc -l < "$work/fresh.txt") catalog rows)."

echo "::group::Every migration runs again without error or change"
for file in $(ls "$root/$dir" | grep -E '^[0-9]{4}_[A-Za-z0-9_]+\.sql$' | sort) next.sql; do
  echo "$file"
  if ! psql_in fresh -1 < "$root/$dir/$file"; then
    echo "::error file=$dir/$file::$file fails when run a second time. Migrations must be idempotent: use IF NOT EXISTS / IF EXISTS and guard data changes."
    exit 1
  fi
done
snapshot fresh "$work/rerun.txt"
if ! diff -u --label "after one run" --label "after a second run" "$work/fresh.txt" "$work/rerun.txt"; then
  echo "::error::Running the migrations a second time changed the schema (diff above). Migrations must be idempotent."
  exit 1
fi
echo "::endgroup::"
echo "Migrations check passed."
