#!/usr/bin/env bash
# The compatibility job already pulls this official image for its service.
# Do not use that service's cluster, credentials, volumes or exposed port.
set -euo pipefail
case "${1:-}" in 15|16|17|18) ;; *) echo "Expected PostgreSQL major 15–18" >&2; exit 2 ;; esac
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
docker run --rm --entrypoint bash \
  -v "$root/docs:/repo/docs:ro" -v "$root/scripts:/repo/scripts:ro" \
  -v "$root/src/Miningcore/Persistence/Postgres/Scripts:/repo/src/Miningcore/Persistence/Postgres/Scripts:ro" \
  -w /repo "postgres:$1" -ec '
    test "$PG_MAJOR" = "$1"
    if ! command -v python3 >/dev/null; then
      apt-get -o Acquire::Retries=3 update -qq
      apt-get -o Acquire::Retries=3 install -y --no-install-recommends python3
    fi
    export MININGCORE_TEST_POSTGRES_BIN="/usr/lib/postgresql/$PG_MAJOR/bin"
    exec gosu postgres bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-operator-schema-privileges.py
  ' bash "$1"
