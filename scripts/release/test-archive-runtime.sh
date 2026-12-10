#!/usr/bin/env bash
# Only the extracted archive and the selected runtime are visible inside the container.
set -euo pipefail
stage=$(realpath "$1")
notes=$2
previous=$(realpath "$3")
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
ubuntu=$(sed -n 's/^Target: Ubuntu \([0-9.]*\) x64$/\1/p' "$stage/BUILD-INFO")
current=/usr/share/dotnet/dotnet
current_mounts=()
case "$ubuntu" in
    26.04)
        image=$(awk '$1 == "FROM" { print $2; exit }' "$repo/packaging/docker/Dockerfile.release")
        ;;
    22.04)
        # Microsoft does not publish a .NET 10 Jammy image. Start with the same
        # pinned Jammy userspace as the release build and expose only runtime files.
        source "$repo/scripts/release/linux-release-targets.sh"
        image=$(docker build -q --build-arg "BASE=$(miningcore_linux_release_target_image "$ubuntu")" - <<'DOCKER'
ARG BASE
FROM ${BASE}
RUN apt-get -o Acquire::Retries=3 update && apt-get install -y --no-install-recommends libicu70 libssl3 libstdc++6 zlib1g && rm -rf /var/lib/apt/lists/*
DOCKER
        )
        current=/serviced/dotnet
        serviced=$(dirname "$(readlink -f "$(command -v dotnet)")")
        for component in dotnet host shared; do
            current_mounts+=(--volume "$serviced/$component:/serviced/$component:ro")
        done
        ;;
    *) echo "Unexpected archive target: $ubuntu" >&2; exit 1 ;;
esac
command='./scripts/release/check-runtime.sh . "$DOTNET_HOST"'
grep -Fxq "$command" "$notes"
grep -Fxq "$command" "$stage/INSTALL.md"
options=(--rm --read-only --network none --cap-drop ALL --security-opt no-new-privileges
         --user "$(id -u):$(id -g)" --tmpfs /tmp --volume "$stage:/staged:ro" --workdir /staged
         --entrypoint /bin/sh)

check_host() {
    local host=$1
    shift
    docker run "${options[@]}" --env "DOTNET_HOST=$host" --env "EXPECTED_UBUNTU=$ubuntu" "$@" "$image" -ec \
        '. /etc/os-release; test "$ID" = ubuntu; test "$VERSION_ID" = "$EXPECTED_UBUNTU"
         sdks=$("$DOTNET_HOST" --list-sdks); test -z "$sdks"
         exec /bin/sh -ec "$1"' sh "$command"
}

output=$(check_host "$current" "${current_mounts[@]}")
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
