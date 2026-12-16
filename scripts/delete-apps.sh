#!/usr/bin/env bash
# Delete Applications (leave, hr, ...) and everything they own from the try-it test database.
#   scripts/delete-apps.sh --all          delete every Application
#   scripts/delete-apps.sh leave hr       delete the named Applications only
#   add --yes to skip the confirmation question
# Dev only: it targets egx_genesis_try, bypasses triggers (so audit rows go too) and cannot be undone.
# To get hr and the other seeded Applications back, run scripts/try-it.sh --reset.
set -euo pipefail
cd "$(dirname "$0")/.."
db=egx_genesis_try
psql() { docker compose exec -T postgres psql -U "${POSTGRES_USER:-egx}" -d "$db" -v ON_ERROR_STOP=1 -q "$@"; }

yes=0; all=0; slugs=()
for arg in "$@"; do
  case "$arg" in
    --yes) yes=1 ;;
    --all) all=1 ;;
    -*) echo "Unknown option $arg" >&2; exit 2 ;;
    *) [[ "$arg" =~ ^[a-z0-9-]+$ ]] || { echo "Bad slug: $arg" >&2; exit 2; }; slugs+=("$arg") ;;
  esac
done
if (( all == 0 && ${#slugs[@]} == 0 )); then
  sed -n 2,6p "$0" | sed 's/^# \{0,1\}//' >&2; exit 2
fi

if (( all )); then filter="true"
else filter="slug IN ($(printf "'%s'," "${slugs[@]}" | sed 's/,$//'))"; fi

targets=$(psql -Atc "SELECT slug FROM applications.applications WHERE $filter ORDER BY slug" | paste -sd, -)
[[ -n "$targets" ]] || { echo "No matching Applications."; exit 0; }
echo "Will delete: $targets (database $db)"
if (( !yes )); then
  read -r -p "Type yes to continue: " answer
  [[ "$answer" == "yes" ]] || { echo "Cancelled."; exit 1; }
fi

psql <<SQL
BEGIN;
SET LOCAL session_replication_role = replica;
CREATE TEMP TABLE doomed ON COMMIT DROP AS
  SELECT id FROM applications.applications WHERE $filter;
DO \$\$
DECLARE t record;
BEGIN
  -- every table that carries application_id, except the Applications table itself
  FOR t IN SELECT table_schema s, table_name n FROM information_schema.columns
           WHERE column_name = 'application_id' AND table_schema NOT IN ('pg_catalog', 'information_schema')
  LOOP
    EXECUTE format('DELETE FROM %I.%I WHERE application_id IN (SELECT id FROM doomed)', t.s, t.n);
  END LOOP;
  -- Elsa keeps one tenant per Application; the tenant id is the Application id
  FOR t IN SELECT table_name n FROM information_schema.columns
           WHERE table_schema = 'Elsa' AND column_name = 'TenantId'
  LOOP
    EXECUTE format('DELETE FROM "Elsa".%I WHERE "TenantId" IN (SELECT id::text FROM doomed)', t.n);
  END LOOP;
  DELETE FROM applications.applications WHERE id IN (SELECT id FROM doomed);
END \$\$;
COMMIT;
SQL
echo "Deleted. Remaining: $(psql -Atc "SELECT coalesce(string_agg(slug, ', '), 'none') FROM applications.applications")"
