#!/usr/bin/env bash
set -euo pipefail

version=28.1
sha256=07f77afd326639145b9ba9562912b2ad2ccec47b8a305bd075b4f4cb127b7ed7
archive="bitcoin-${version}-x86_64-linux-gnu.tar.gz"
archive_path="$RUNNER_TEMP/$archive"
install_root="$RUNNER_TEMP/bitcoin-${version}"

curl --fail --location --retry 3 --output "$archive_path" \
  "https://bitcoincore.org/bin/bitcoin-core-${version}/$archive"
echo "$sha256  $archive_path" | sha256sum --check --strict
tar -xzf "$archive_path" -C "$RUNNER_TEMP"
test -x "$install_root/bin/bitcoind"

echo "MININGCORE_TEST_BITCOIND=$install_root/bin/bitcoind" >> "$GITHUB_ENV"
