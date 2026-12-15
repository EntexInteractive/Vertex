-- Unreleased schema changes. Every schema change goes here, never into a numbered file: those are released and frozen.
--
-- The server runs this file again whenever its content changes, so every statement must be safe to re-run:
-- CREATE ... IF NOT EXISTS, ADD COLUMN IF NOT EXISTS, DROP ... IF EXISTS, guarded UPDATEs. Drop a column or table one
-- release after the code stops using it, so the previous server version still works if a release is rolled back.
-- Timestamps are BIGINT Unix milliseconds.
--
-- When a release is cut, scripts/freeze-migrations.sh renames this file to the next NNNN_v<version>.sql and starts a new
-- one. Keep this comment block at the top: the script drops it from the released file.

