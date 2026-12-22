#!/usr/bin/env bash
set -euo pipefail
[[ $EUID != 0 && $# == 1 && $1 =~ ^[a-zA-Z0-9]{60,160}$ ]]
here=$(cd -- "$(dirname -- "$0")" && pwd)
# WSL2 only. The miner gets the GPU and a private loopback, not the lab's
# network, repository, wallet files, home, inherited credentials or RPC ports.
exec timeout -k 3 90 bwrap --unshare-all --die-with-parent --new-session --clearenv \
  --setenv PATH /usr/bin:/bin --setenv HOME /tmp --setenv LD_LIBRARY_PATH /usr/lib/wsl/lib \
  --ro-bind /usr /usr --symlink usr/lib /lib --symlink usr/lib64 /lib64 --symlink usr/bin /bin \
  --ro-bind /etc/ld.so.cache /etc/ld.so.cache --tmpfs /tmp --chdir /tmp --proc /proc \
  --dev /dev --dev-bind /dev/dxg /dev/dxg --ro-bind "$here/zano-rigel.py" /bridge.py \
  --ro-bind "$here/../../build/test-lab/334/rigel-1.23.2-linux/rigel" /rigel \
  /usr/bin/python3 -I /bridge.py "$1"
