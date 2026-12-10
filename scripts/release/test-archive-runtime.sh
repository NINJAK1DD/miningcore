#!/usr/bin/env bash
# Only the extracted archive and the selected runtime are visible inside the container.
set -euo pipefail
stage=$(realpath "$1")
notes=$2
previous=$(realpath "$3")
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
image=$(awk '$1 == "FROM" { print $2; exit }' "$repo/packaging/docker/Dockerfile.release")
command='./scripts/release/check-runtime.sh . "$DOTNET_HOST"'
grep -Fxq "$command" "$notes"
grep -Fxq "$command" "$stage/INSTALL.md"
options=(--rm --read-only --network none --cap-drop ALL --security-opt no-new-privileges
         --user "$(id -u):$(id -g)" --tmpfs /tmp --volume "$stage:/staged:ro" --workdir /staged
         --entrypoint /bin/sh)

check_host() {
    local host=$1
    shift
    docker run "${options[@]}" --env "DOTNET_HOST=$host" "$@" "$image" -ec \
        'sdks=$("$DOTNET_HOST" --list-sdks); test -z "$sdks"
         exec /bin/sh -ec "$1"' sh "$command"
}

output=$(check_host /usr/share/dotnet/dotnet)
echo "$output"
grep -Fq 'PKCS binding accepted:' <<<"$output"
grep -Fq 'NBitcoin.Zcash BLAKE2b runtime binding succeeded:' <<<"$output"

status=0
output=$(check_host /previous/dotnet --volume "$previous/dotnet:/previous/dotnet:ro" \
    --volume "$previous/host:/previous/host:ro" --volume "$previous/shared:/previous/shared:ro" 2>&1) || status=$?
echo "$output"
test "$status" -eq 150
grep -Fq 'You must install or update .NET' <<<"$output"
grep -Fq '10.0.15' <<<"$output"
