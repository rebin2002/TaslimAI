#!/usr/bin/env bash
set -euo pipefail
umask 077

dir=$(cd "$(dirname "$0")" && pwd)
pg_bin=${PG_BINDIR:-}
if [[ -z "$pg_bin" ]]; then
  pg_bin=$(pg_config --bindir)
fi
private_root=$(mktemp -d)
started=false
cleanup() {
  if [[ "$started" == true ]]; then
    "$pg_bin/pg_ctl" -D "$private_root/data" -w -m fast stop >/dev/null
  fi
  rm -rf "$private_root"
}
trap cleanup EXIT

export TASLIM_QUALIFIER_PORT
TASLIM_QUALIFIER_PORT=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()')
export TASLIM_QUALIFIER_CLUSTER
TASLIM_QUALIFIER_CLUSTER=$(python3 -c 'import uuid; print(uuid.uuid4().hex)')
"$pg_bin/initdb" -D "$private_root/data" -A trust -U qualifier699 --no-locale -E UTF8 >"$private_root/init.log"
"$pg_bin/pg_ctl" -D "$private_root/data" -l "$private_root/postgres.log" -w -o "-c cluster_name=$TASLIM_QUALIFIER_CLUSTER -c unix_socket_directories='' -h 127.0.0.1 -p $TASLIM_QUALIFIER_PORT" start >/dev/null
started=true
dotnet test "$dir/FreeTierPostgresQualification.csproj" "$@"
