#!/usr/bin/env bash
# Rehearse adding the Movie decision migration after the refreshed main migration frontier.
set -euo pipefail
base=${PR_BASE_SHA:?}
head=${PR_HEAD_SHA:?}
migration=20261005160000_AddMovieMissingInsertDecisions
retained_migration=20261127200658_RecordProviderFinalizationOutcome
retained_chat_migration=20261130092500_RecordChatRegenerationTarget
retained_upscale_migration=20261121191233_EnforceMovieTakeUpscaleActiveRequest
path="apps/api/Persistence/Migrations/$migration.cs"
[[ $base =~ ^[0-9a-f]{40}$ && $head =~ ^[0-9a-f]{40}$ ]]
git cat-file -e "$base^{commit}"
git cat-file -e "$head^{commit}"
if git cat-file -e "$base:$path" 2>/dev/null || ! git cat-file -e "$head:$path" 2>/dev/null; then
  echo "This PR does not introduce the Movie decision migration."
  exit 0
fi

# Every connection below points at a loopback-only disposable PostgreSQL 18 database.
db="${MOVIE_UPGRADE_DATABASE:-taslim_movie_upgrade}"
case "$db" in
  taslim_movie_upgrade | taslim_pg18_movie_upgrade) ;;
  *) echo "Refusing a non-disposable Movie migration rehearsal database name." >&2; exit 1 ;;
esac
pg_port=5432
if [[ ${1:-} == --isolated-pg18 ]]; then
  # The existing Autopilot gate runs on PG15. This rehearsal needs its own PG18 instance.
  POSTGRES_SERVICE_ID=$(docker run --detach --rm --publish 127.0.0.1::5432 \
    --env POSTGRES_USER=taslim --env POSTGRES_PASSWORD=change-me \
    postgres:18@sha256:c7fedce47eff6a78cb35dad6b627f0d684107f75ab15c0870e40c093766ba452)
  cleanup_pg18() { docker rm -f "$POSTGRES_SERVICE_ID" >/dev/null; }
  trap cleanup_pg18 EXIT
  pg_port=$(docker inspect --format '{{(index (index .NetworkSettings.Ports "5432/tcp") 0).HostPort}}' "$POSTGRES_SERVICE_ID")
  for ((i=0; i<60; i++)); do
    if docker exec "$POSTGRES_SERVICE_ID" pg_isready -h 127.0.0.1 -U taslim >/dev/null; then break; fi
    sleep 1
  done
  docker exec "$POSTGRES_SERVICE_ID" pg_isready -h 127.0.0.1 -U taslim
fi
connection="Host=127.0.0.1;Port=$pg_port;Database=$db;Username=taslim;Password=change-me"
export ConnectionStrings__Postgres="$connection" Database__ApplyMigrations=false
psql_in() {
  if [[ -n ${POSTGRES_SERVICE_ID:-} ]]; then
    docker exec -i "$POSTGRES_SERVICE_ID" psql -X -qAt -v ON_ERROR_STOP=1 -U taslim "$@"
  else
    PGPASSWORD=change-me psql -X -qAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 5432 -U taslim "$@"
  fi
}
sql() { psql_in -d "$db" "$@"; }
history() { sql -c 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C"'; }
server_version_num() { sql -c 'SHOW server_version_num'; }
fixture() {
  sql <<'SQL'
SELECT row_to_json(w) FROM "Workspaces" w WHERE "Id"='00000000-0000-4000-8000-000000000001';
SELECT row_to_json(a) FROM "AcademicEvidenceAuditEvents" a WHERE "SourceId"='00000000-0000-4000-8000-000000000002';
SQL
}
work=$(mktemp -d)
cleanup() {
  git worktree remove --force "$work/base" 2>/dev/null || true
  git worktree remove --force "$work/candidate" 2>/dev/null || true
  if declare -F cleanup_pg18 >/dev/null; then cleanup_pg18; fi
  rmdir "$work"
}
trap cleanup EXIT
git worktree add --quiet --detach "$work/base" "$base"
git worktree add --quiet --detach "$work/candidate" "$head"
migrate() (
  cd "$1"
  dotnet tool restore
  dotnet ef database update --project apps/api --startup-project apps/api --connection "$connection"
)

psql_in -d postgres -c "CREATE DATABASE $db"
server_version=$(server_version_num)
[[ $server_version =~ ^18[0-9]{4}$ ]] || { echo "Expected PostgreSQL 18, got server_version_num=$server_version" >&2; exit 1; }
echo "Apply the PR base $base to the disposable PostgreSQL 18 database"
migrate "$work/base"
before=$(history)
grep -Fxq '20261124065935_AddAcademicResearchIntegration' <<<"$before"
grep -Fxq "$retained_migration" <<<"$before"
grep -Fxq '20261130081500_EnforceMovieFinalMasterActiveRequest' <<<"$before"
grep -Fxq "$retained_chat_migration" <<<"$before"
grep -Fxq "$retained_upscale_migration" <<<"$before"
# Record live index identities and definitions from the refreshed main migration frontier.
final_master_index() {
  sql -c 'SELECT indexrelid::text || $$|$$ || pg_get_indexdef(indexrelid) FROM pg_index WHERE indexrelid = to_regclass($$public."UX_MovieFinalMasters_ActiveTakeProfile"$$) AND indisvalid AND indisready AND indisunique'
}
upscale_index() {
  sql -c 'SELECT indexrelid::text || $$|$$ || pg_get_indexdef(indexrelid) FROM pg_index WHERE indexrelid = to_regclass($$public."UX_MovieTakeUpscaleAudit_Active"$$) AND indisvalid AND indisready AND indisunique'
}
master_index_before=$(final_master_index)
[[ -n $master_index_before ]]
upscale_index_before=$(upscale_index)
[[ -n $upscale_index_before ]]
echo "Verified the base retains $retained_migration, $retained_chat_migration, the #306 active final-master index, and the #312 unique upscale index"
if grep -Fxq "$migration" <<<"$before"; then exit 1; fi
[[ $(sql -c "SELECT to_regclass('public.\"MovieMissingInsertDecisions\"') IS NULL") == t ]]
sql <<'SQL'
INSERT INTO "Workspaces" ("Id","Name","Slug","Type","IsArchived","CreatedAt","UpdatedAt")
VALUES ('00000000-0000-4000-8000-000000000001','Upgrade rehearsal','upgrade-rehearsal','Personal',false,now(),now());
INSERT INTO "AcademicEvidenceAuditEvents"
("Sequence","SourceId","WorkspaceId","EventKind","ActorKind","PayloadCanonical","OccurredAtUtc","PreviousHash","EntryHash")
VALUES (1,'00000000-0000-4000-8000-000000000002','00000000-0000-4000-8000-000000000001',
        'upgrade-rehearsal','system','{}',now(),repeat('0',64),repeat('1',64));
SQL
seed=$(fixture)
[[ $(wc -l <<<"$seed") -eq 2 ]]

echo "Upgrade the same database to $head"
migrate "$work/candidate"
expected=$(printf '%s\n' "$before" "$migration" | LC_ALL=C sort)
[[ $(history) == "$expected" && $(fixture) == "$seed" && $(final_master_index) == "$master_index_before" && $(upscale_index) == "$upscale_index_before" ]]
table_oid=$(sql -c "SELECT 'public.\"MovieMissingInsertDecisions\"'::regclass::oid")
[[ $table_oid =~ ^[0-9]+$ ]]
[[ $(sql -c "SELECT count(*) FROM pg_constraint WHERE conrelid='$table_oid'::oid AND contype='f'") == 4 ]]

echo "Repeat the upgrade and verify migration history, table identity, rows, and both active indexes"
migrate "$work/candidate"
[[ $(history) == "$expected" && $(fixture) == "$seed" && $(final_master_index) == "$master_index_before" && $(upscale_index) == "$upscale_index_before" ]]
[[ $(sql -c "SELECT 'public.\"MovieMissingInsertDecisions\"'::regclass::oid") == "$table_oid" ]]
echo "PASS: base and academic rows survived, both active indexes remained identical, the Movie decision table was added once, and the repeat was a no-op."
