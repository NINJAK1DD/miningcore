#!/usr/bin/env bash
set -euo pipefail
if [[ $(id -u) == 0 ]]; then
  echo 'Run as an ordinary user: PostgreSQL TLS fixtures cannot run as root.' >&2
  exit 1
fi
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
cd "$repo"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_UI_LANGUAGE=en LC_ALL=C
export MININGCORE_TEST_BITCOIND=/opt/miningcore-test-lab/bin/bitcoind
export MININGCORE_TEST_LITECOIND=/opt/miningcore-test-lab/bin/litecoind
export MININGCORE_TEST_DOGECOIND=/opt/miningcore-test-lab/bin/dogecoind
if [[ -z ${MININGCORE_TEST_POSTGRES:-} ]]; then
  export MININGCORE_TEST_ROUTE_DRILL=1
  exec bash "$repo/scripts/test-lab/with-postgres.sh" bash "$0" "$@"
fi
pg_bins=(/usr/lib/postgresql/*/bin/initdb)
export MININGCORE_TEST_POSTGRES_BIN="${MININGCORE_TEST_POSTGRES_BIN:-$(dirname "${pg_bins[-1]}")}"
for binary in "$MININGCORE_TEST_BITCOIND" "$MININGCORE_TEST_LITECOIND" \
  "$MININGCORE_TEST_DOGECOIND" "$MININGCORE_TEST_POSTGRES_BIN/initdb"; do
  test -x "$binary" || { echo "Missing test dependency: $binary" >&2; exit 1; }
done
bash scripts/release/verify-ubuntu-dotnet-sdk.sh
python3 scripts/release/sync-pps-arithmetic-migration.py --check
dotnet restore src --disable-parallel
mkdir -p build/test-lab
: > build/test-lab/build.log
bash scripts/release/run-warning-audited-dotnet.sh build/test-lab/build.log \
  build src --no-restore --no-incremental
python3 scripts/test-lab/test-recovery-socket-copy.py src/Miningcore/bin/Debug/net10.0/Miningcore.dll
if [[ ${MININGCORE_TEST_ROUTE_DRILL:-0} == 1 ]]; then
  python3 scripts/test-lab/test-merged-route-restore.py | tee build/test-lab/merged-route-restore.log
  MININGCORE_TEST_RESTORED_DATABASE=$(tail -1 build/test-lab/merged-route-restore.log)
  export MININGCORE_TEST_RESTORED_DATABASE
fi
dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj --no-build --no-restore \
  --logger 'trx;LogFileName=ubuntu-test-lab.trx' --results-directory build/test-lab "$@"
