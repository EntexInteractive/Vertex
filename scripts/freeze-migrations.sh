#!/usr/bin/env bash
# Copyright 2026 Entex Interactive
#
# Freezes the unreleased schema changes for a release: renames Vertex.Server/Database/Migrations/next.sql to the next
# numbered migration (0002_v0_3_0.sql for 0.3.0) and starts an empty next.sql. Run it on a branch from main before
# pushing release/<version>, and merge it through a pull request, so main and the release agree on the file:
#
#   scripts/freeze-migrations.sh 0.3.0
#
# Does nothing when next.sql has no statements (the release changes no schema). Safe to re-run.

set -euo pipefail

version="${1:-}"
version="${version#v}"
if ! [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "Usage: scripts/freeze-migrations.sh <version>   (e.g. 0.3.0 or 0.3.0-beta.1)" >&2
  exit 1
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dir="$root/Vertex.Server/Database/Migrations"
next="$dir/next.sql"

# Lines other than blank ones and -- comments. The server and the release workflow use the same rule.
has_statements() { grep -v '^[[:space:]]*--' "$1" | tr -d '\r' | grep -q '[^[:space:]]'; }

if [[ ! -f "$next" ]] || ! has_statements "$next"; then
  echo "next.sql has no schema changes, so $version needs no migration. Nothing to freeze."
  exit 0
fi

name="v${version//[^0-9A-Za-z]/_}"
if existing=$(ls "$dir" | grep -E "^[0-9]{4}_${name}\.sql$"); then
  echo "$existing already holds the changes for $version. Put further changes in a later release." >&2
  exit 1
fi

last=$(ls "$dir" | grep -E '^[0-9]{4}_[A-Za-z0-9_]+\.sql$' | sort | tail -n 1)
number=$(printf '%04d' $(( 10#${last:0:4} + 1 )))
frozen="$dir/${number}_${name}.sql"

# The leading comment block is next.sql's instructions; the released file gets a one-line header instead.
header=$(awk '!/^[[:space:]]*--/ { exit } { print }' "$next")
{
  echo "-- Schema changes released in Vertex $version. Frozen: never edit this file; put new changes in next.sql."
  echo
  awk 'body { print; next } !/^[[:space:]]*--/ { body = 1; if (NF) print }' "$next" | sed '/./,$!d'
} > "$frozen"
{
  printf '%s\n\n' "$header"
} > "$next"

echo "Froze next.sql as Database/Migrations/$(basename "$frozen") and started an empty next.sql."
echo "Next: merge this through a pull request into main, then push release/$version from main."
