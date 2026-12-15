-- Copyright 2026 Entex Interactive
--
-- Prints the schema of the Vertex database as sorted text lines, for check-migrations.sh to compare an upgraded
-- database with a fresh one. Sorted catalog rows rather than pg_dump, so column order (which differs between a table
-- created whole and one given a column later) doesn't count as a difference. The migration journal is left out.

WITH user_schemas AS (
    SELECT oid, nspname FROM pg_namespace
    WHERE nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast') AND nspname NOT LIKE 'pg_temp_%' AND nspname NOT LIKE 'pg_toast_temp_%'
),
relations AS (
    SELECT c.oid, s.nspname || '.' || c.relname AS name, c.relkind, c.reloptions
    FROM pg_class c JOIN user_schemas s ON s.oid = c.relnamespace
    WHERE NOT (s.nspname = 'public' AND c.relname LIKE 'schema_migrations%')
)
SELECT line FROM (
    SELECT 'schema ' || nspname AS line FROM user_schemas
    UNION ALL
    SELECT 'relation ' || name || ' kind=' || relkind::text || ' options=' || coalesce(array_to_string(reloptions, ','), '')
    FROM relations WHERE relkind IN ('r', 'p', 'v', 'm', 'S')
    UNION ALL
    SELECT 'column ' || r.name || '.' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
           || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END
           || CASE WHEN a.attidentity <> '' THEN ' identity=' || a.attidentity::text ELSE '' END
           || coalesce(' default ' || pg_get_expr(d.adbin, d.adrelid), '')
    FROM relations r
    JOIN pg_attribute a ON a.attrelid = r.oid AND a.attnum > 0 AND NOT a.attisdropped
    LEFT JOIN pg_attrdef d ON d.adrelid = r.oid AND d.adnum = a.attnum
    WHERE r.relkind IN ('r', 'p', 'v', 'm')
    UNION ALL
    SELECT 'constraint ' || r.name || ' ' || con.conname || ' ' || pg_get_constraintdef(con.oid)
    FROM pg_constraint con JOIN relations r ON r.oid = con.conrelid
    UNION ALL
    SELECT 'index ' || pg_get_indexdef(i.indexrelid)
    FROM pg_index i JOIN relations r ON r.oid = i.indrelid
    UNION ALL
    SELECT 'view ' || name || ' ' || pg_get_viewdef(oid) FROM relations WHERE relkind IN ('v', 'm')
    UNION ALL
    SELECT 'function ' || s.nspname || '.' || p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ') ' || md5(pg_get_functiondef(p.oid))
    FROM pg_proc p JOIN user_schemas s ON s.oid = p.pronamespace WHERE p.prokind IN ('f', 'p')
    UNION ALL
    SELECT 'trigger ' || pg_get_triggerdef(t.oid) FROM pg_trigger t JOIN relations r ON r.oid = t.tgrelid WHERE NOT t.tgisinternal
    UNION ALL
    SELECT 'type ' || s.nspname || '.' || t.typname || ' ' || t.typtype::text || coalesce(' ' || (SELECT string_agg(e.enumlabel, ',' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid), '')
    FROM pg_type t JOIN user_schemas s ON s.oid = t.typnamespace WHERE t.typtype IN ('e', 'd')
) lines
ORDER BY line;
