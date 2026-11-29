#!/usr/bin/env bash
# Official multi-arch manifests pinned 2026-11-29; refresh all four with maintenance updates.
# Run the Python driver on the host. No apt install or network in the test container.
set -euo pipefail
case "${1:-}" in
  15) digest=868b5ee219026c0f34c99d696d4494ccb3705cf1a18bed1e0b9de64d9c011ccd ;;
  16) digest=ce81150802644ddfac1db4da9e63be6f2a3818aa6ee98a7a28838aeea65dc37a ;;
  17) digest=97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9 ;;
  18) digest=64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 ;;
  *) echo "Expected PostgreSQL major 15–18" >&2; exit 2 ;;
esac
root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
export POSTGRES_PASSWORD
POSTGRES_PASSWORD=$(python3 -c 'import secrets; print(secrets.token_hex(32))')
cid=$(docker run --detach --network none --user postgres -w "$root" \
  -v "$root/scripts:$root/scripts:ro" \
  -v "$root/src/Miningcore/Persistence/Postgres/Scripts:$root/src/Miningcore/Persistence/Postgres/Scripts:ro" \
  -e POSTGRES_PASSWORD -e POSTGRES_USER=miningcore -e POSTGRES_DB=miningcore_tests \
  -e PGDATA=/tmp/miningcore-lab-postgres.matrix/data -e POSTGRES_INITDB_ARGS='--auth=scram-sha-256 --no-locale' \
  "postgres:$1@sha256:$digest")
trap 'docker rm -fv "$cid" >/dev/null' EXIT
# The temporary init server uses only its Unix socket. Wait for the final TCP server.
for ((i=0; i<60; i++)); do
  if docker exec "$cid" pg_isready -qh 127.0.0.1 -U miningcore -d miningcore_tests; then break; fi
  sleep 1
done
docker exec "$cid" pg_isready -h 127.0.0.1 -U miningcore -d miningcore_tests
export MININGCORE_TEST_POSTGRES_CONTAINER="$cid" MININGCORE_TEST_POSTGRES_BIN="/usr/lib/postgresql/$1/bin"
export MININGCORE_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Username=miningcore;Password=$POSTGRES_PASSWORD;Database=miningcore_tests"
unset POSTGRES_PASSWORD
python3 "$root/scripts/test-lab/test-operator-schema-privileges.py"
