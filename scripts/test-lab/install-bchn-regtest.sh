#!/usr/bin/env bash
# Private, disposable Linux x86-64 lab dependency; never replace the system daemon.
set -euo pipefail
umask 077
[[ $# == 1 && -n $1 && $1 == /* && ! -e $1 ]] || { echo "Supply an unused absolute directory" >&2; exit 64; }
mkdir -- "$1"
cd -- "$1"
archive=bitcoin-cash-node-29.2.0-x86_64-linux-gnu.tar.gz
sha=23bbe9ff749136a9b832a2a59023ce76a5391322c1ea2f4f24b5b91f035081bc
curl --proto '=https' --proto-redir '=https' --fail --location --retry 3 --connect-timeout 15 --max-time 180 \
    -o "$archive" "https://github.com/bitcoin-cash-node/bitcoin-cash-node/releases/download/v29.2.0/$archive"
echo "$sha  $archive" | sha256sum --check --strict
tar --no-same-owner -xzf "$archive" --strip-components=1 \
    bitcoin-cash-node-29.2.0/bin/bitcoind bitcoin-cash-node-29.2.0/bin/bitcoin-cli
test -x bin/bitcoind
test -x bin/bitcoin-cli
