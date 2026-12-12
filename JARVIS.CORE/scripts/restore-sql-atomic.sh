#!/bin/sh
# ADR 0078 E351-3: restore a pg_dump custom-format file AND its restored-set marker in ONE transaction, so a restored database
# can never exist without its HostingState identity. Connection comes from PGHOST/PGPORT/PGUSER/PGPASSWORD/PGDATABASE.
#   restore-sql-atomic.sh <dump file> <set id>
# The transaction is opened and committed by this script, not by psql options: if pg_restore fails part-way, no COMMIT is sent,
# and psql's session ends with the transaction rolled back. Success is decided by reading the committed marker back.
# JARVIS_TEST_FAIL_AFTER_DATA=1 injects a failure after the data and before the marker (tests only).
set -eu
dump="$1"; set_id="$2"
case "$set_id" in ''|*[!A-Za-z0-9._-]*) echo "Refusing: the set id is not a plain identifier." >&2; exit 2 ;; esac
[ -f "$dump" ] || { echo "Dump not found: $dump" >&2; exit 2; }
{
  echo 'BEGIN;'
  pg_restore --no-owner --no-privileges -f - "$dump"
  if [ "${JARVIS_TEST_FAIL_AFTER_DATA:-}" = 1 ]; then echo 'SELECT 1/0;'; fi
  echo "INSERT INTO public.\"HostingState\" (\"Id\", \"RestoredSetId\", \"RestoredAt\") VALUES (1, '$set_id', now())"
  echo "  ON CONFLICT (\"Id\") DO UPDATE SET \"RestoredSetId\" = EXCLUDED.\"RestoredSetId\", \"RestoredAt\" = EXCLUDED.\"RestoredAt\";"
  echo 'COMMIT;'
} | psql -X -q -v ON_ERROR_STOP=1 >/dev/null 2>&1 || true
marked=$(psql -X -tA -c 'SELECT "RestoredSetId" FROM public."HostingState" WHERE "Id" = 1' 2>/dev/null || true)
if [ "$marked" != "$set_id" ]; then
  echo "Restore failed: the data and its restored marker were not committed together; nothing was kept." >&2
  exit 3
fi
echo "Restored with marker $set_id."
