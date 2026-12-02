#!/usr/bin/env bash
set -Eeuo pipefail

# An isolated PostgreSQL cluster is created inside this container on every boot.
# Never accept DATABASE_URL or a Railway-managed database connection.
unset DATABASE_URL
export ASPNETCORE_ENVIRONMENT=Qualification DOTNET_ENVIRONMENT=Qualification
export PGDATA="$(mktemp -d /tmp/qualification-pg.XXXXXX)"
export QUALIFICATION_DATABASE_CONNECTION='Host=127.0.0.1;Port=5432;Database=qualification;Username=qualification;Pooling=false;Timeout=5;Command Timeout=10'
export ConnectionStrings__Postgres="$QUALIFICATION_DATABASE_CONNECTION"
export Database__ApplyMigrations=true

PG_BINDIR="$(dirname "$(find /usr/lib/postgresql -type f -name initdb -print -quit)")"
if [[ ! -x "$PG_BINDIR/initdb" || ! -x "$PG_BINDIR/createdb" || ! -x "$PG_BINDIR/pg_ctl" ]]; then exit 1; fi
"$PG_BINDIR/initdb" -D "$PGDATA" --username=qualification --auth-local=trust --auth-host=trust --encoding=UTF8 --no-locale >/dev/null 2>&1
"$PG_BINDIR/pg_ctl" -D "$PGDATA" -l /dev/null -o "-h 127.0.0.1 -p 5432 -k $PGDATA" -w start >/dev/null 2>&1
"$PG_BINDIR/createdb" -h 127.0.0.1 -p 5432 -U qualification qualification >/dev/null 2>&1

api_pid=''
cleanup() {
  if [[ -n "$api_pid" ]]; then
    kill -TERM "$api_pid" 2>/dev/null || true
    wait "$api_pid" 2>/dev/null || true
  fi
  "$PG_BINDIR/pg_ctl" -D "$PGDATA" -m fast -w stop >/dev/null 2>&1 || true
  rm -rf "$PGDATA"
}
trap cleanup EXIT INT TERM

dotnet /app/Taslim.Api.dll --urls http://127.0.0.1:5187 >/dev/null 2>&1 &
api_pid="$!"
dotnet /app/Taslim.PrivateMovieQualification.dll
