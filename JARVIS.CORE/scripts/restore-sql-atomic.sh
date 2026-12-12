#!/bin/sh
# ADR 0078 E351-3: restore a pg_dump custom-format file AND its restored-set marker in ONE transaction, so a restored database
# can never exist without its HostingState identity, and never with only part of its data. Connection comes from
# PGHOST/PGPORT/PGUSER/PGPASSWORD/PGDATABASE.
#   restore-sql-atomic.sh <dump file> <set id>
# 1. pg_restore first writes the complete SQL to a private file. Any failure there (including a valid prefix followed by an
#    error) stops here: nothing has been sent to the database.
# 2. Only then is BEGIN, that SQL, the marker and COMMIT sent to psql with ON_ERROR_STOP; a SQL error rolls everything back.
# 3. Both exit codes are checked, and the committed marker is read back as the final proof.
# Test hooks (tests only): JARVIS_TEST_FAIL_AFTER_DATA=1 injects a SQL error after the data; PG_RESTORE names the producer.
set -eu
dump="$1"; set_id="$2"
case "$set_id" in ''|*[!A-Za-z0-9._-]*) echo "Refusing: the set id is not a plain identifier." >&2; exit 2 ;; esac
[ -f "$dump" ] || { echo "Dump not found: $dump" >&2; exit 2; }
umask 077
sql=$(mktemp)
trap 'rm -f "$sql"' EXIT INT TERM
if ! "${PG_RESTORE:-pg_restore}" --no-owner --no-privileges -f "$sql" "$dump"; then
  echo "Restore failed: pg_restore did not complete; nothing was sent to the database." >&2
  exit 4
fi
status=0
{
  echo 'BEGIN;'
  cat "$sql"
  if [ "${JARVIS_TEST_FAIL_AFTER_DATA:-}" = 1 ]; then echo 'SELECT 1/0;'; fi
  echo "INSERT INTO public.\"HostingState\" (\"Id\", \"RestoredSetId\", \"RestoredAt\") VALUES (1, '$set_id', now())"
  echo "  ON CONFLICT (\"Id\") DO UPDATE SET \"RestoredSetId\" = EXCLUDED.\"RestoredSetId\", \"RestoredAt\" = EXCLUDED.\"RestoredAt\";"
  echo 'COMMIT;'
} | psql -X -q -v ON_ERROR_STOP=1 >/dev/null 2>&1 || status=$?
if [ "$status" -ne 0 ]; then
  echo "Restore failed: the SQL did not apply (psql exit $status); the transaction was rolled back." >&2
  exit 3
fi
marked=$(psql -X -tA -c 'SELECT "RestoredSetId" FROM public."HostingState" WHERE "Id" = 1' 2>/dev/null || true)
if [ "$marked" != "$set_id" ]; then
  echo "Restore failed: the data and its restored marker were not committed together." >&2
  exit 3
fi
echo "Restored with marker $set_id."
