# Miningcore SV2 transport

Miningcore can start an experimental Noise listener on IPv4 loopback for a Linux Bitcoin SHA-256d regtest pool. Enabling the listener alone authenticates the server and returns an encrypted `SetupConnection.Error`. A second opt-in enables standard mining channels for pool-issued work. Both switches default to false. Independent human security approval remains a production release gate.

The [standalone identity crate](server-identity/README.md) records the exact upstream APIs, custody guarantees, licensing and tests. The [architecture and capability matrix](../../docs/stratum-v2-design.md) tracks the rest of issue #190.

## Keys and certificates

Use a private working directory owned by the account performing each operation (mode 0700, with protected parent directories). Use versioned filenames for rotation. Private files are created with mode 0600. The CLI disables Linux process dumps before touching key material and refuses to overwrite an existing credential.

1. On the **offline authority host**, run `sv2-cert generate authority.key`. Preserve the authority secret offline and publish the printed Base58Check authority public key over your trusted operator channel.
2. On the **online server**, run `sv2-cert generate server-1.key`. Transfer its printed x-only public key hex to the offline signer. Keep the server secret on the online host.
3. On the offline host, run `sv2-cert issue authority.key SERVER_PUBLIC_HEX FROM_UNIX UNTIL_UNIX server-1.cert`. The two timestamps are unsigned UTC Unix seconds. Transfer only the resulting 74-byte certificate to the service account.
4. On the server, run `sv2-cert verify server-1.key server-1.cert AUTHORITY_BASE58CHECK`. Verification checks exact lengths, file permissions, signature, certificate version, key binding and the current time. Every new responder also checks its certificate validity. Its expiry is available as a UTC Unix timestamp.

For rotation, create a second server key and obtain a new certificate from the same authority with an overlapping validity window. Verify it before selecting it for new sessions. Keep the first pair available through its planned overlap only if both files are still trusted and the certificate remains valid. If a server key is compromised, remove it from service and close its existing sessions. Previously issued certificates remain usable by holders of the compromised key until they expire. Changing the authority requires miners and translators to install the new trusted public key explicitly.

## Build and test

```bash
cargo test --release --locked --manifest-path src/Miningcore.StratumV2/Cargo.toml
cargo build --release --locked --manifest-path src/Miningcore.StratumV2/Cargo.toml
```

The `noise_sv2` dependency is fixed at the approved upstream merge that accepts pre-issued certificates. The released client used by the [compatibility lab](../../docs/stratum-v2-design.md) remains pinned separately. A server never supplies the offline signing secret to the responder constructor.

## Managed interoperability in the documented lab

From a clean Linux checkout with the documented private .NET SDK on PATH, build the released-client wire probe and the transport binaries into one lab-only directory. The environment variable opts into the live managed test. The Bitcoin node, PostgreSQL and .NET prerequisites are described in the [Ubuntu lab guide](../../scripts/test-lab/README.md).

```bash
target=$(mktemp -d)
cargo build --release --locked --target-dir "$target" --manifest-path scripts/test-lab/sv2-wire/Cargo.toml
cargo build --release --locked --workspace --target-dir "$target" --manifest-path src/Miningcore.StratumV2/Cargo.toml
export MININGCORE_TEST_SV2_TOOLS="$target/release"
bash scripts/test-lab/run-tests.sh --filter FullyQualifiedName~Sv2TransportTests
```

The xUnit fixture removes the offline signing directory before starting the actual worker. It opens a loopback socket, checks the released client's disconnect after a wrong authority, then exchanges and verifies an encrypted Common setup request and reply with the correct authority. The reply is produced by a test fixture. It grants no mining channel and records no shares. The separate SRI reference topology exercises a real external miner and Bitcoin node.

## Worker protocol and limits

The child exposes only inherited stdin/stdout. The host checks a fixed protocol magic with major version 1 and a fresh 16-byte nonce; the child echoes both and returns certificate expiry. Each request and reply has a one-byte operation, 64-bit connection ID, 64-bit request sequence and 32-bit length in little-endian order. The parent assigns new connection IDs monotonically inside the serialized IPC exchange. Sequence or generation disagreement retires the process. A closed connection ID cannot be reopened in that generation.

An open operation carries the 64-byte initiator act. Subsequent requests carry an encrypted 22-byte header, one payload chunk, an outbound frame, or a close. The child authenticates the header, applies per-message size and aggregate limits, then returns the exact size of the next authenticated chunk or a complete frame. A session is retired on authentication failure. The child caps sessions at 256, incomplete payload reservations at 16 MiB, and individual plaintext frames at 256 KiB. Parent socket reads have an idle deadline and an absolute in-progress frame deadline. Ciphertext writes are serialized per peer. The child has no wallet, database connection, channel-credit API or share-success policy.

The host reserves the SV2 socket in the same cluster-wide transaction as the V1 sockets. After the job manager identifies the network, it starts one private worker and verifies its readiness before activating the pool sockets and announcing the pool online. An invalid configuration rolls back startup. The listener applies the pool's address and rate limits and bans. Up to 16 peers per pool and 32 per process may perform the handshake and setup concurrently. Both stages have five-second deadlines. On helper loss, the owner closes the SV2 socket and drains its peers. V1 continues serving. Restart the host to create a fresh helper generation. Host shutdown closes both listeners and reaps the helper. Normal exclusive-bind retry policy applies during restart.

## Enable the regtest listener

Build the locked workspace on Linux as described above. Install only `miningcore-sv2-transport` beside `Miningcore.dll` in an application directory writable only by the deploying administrator. Give the service account read access to its separately provisioned credentials. Add the following object to the enabled Bitcoin pool in its private JSON config. Substitute your protected file paths, available port and offline authority's public pin.

```json
"experimentalSv2": {
  "enabled": true,
  "port": 3346,
  "serverKeyFile": "/var/lib/miningcore/sv2/server.key",
  "certificateFile": "/var/lib/miningcore/sv2/server.cert",
  "authorityPublicKey": "REPLACE_WITH_BASE58CHECK_AUTHORITY_PUBLIC_KEY"
}
```

Omitting the object or setting `enabled` to false requires no helper or credential files. Internal Stratum must be enabled. Existing V1 ports may coexist or the `ports` dictionary may be empty for an SV2-only lab. The listener binds to `127.0.0.1`. Its binary protocol has its own port. The canonical Bitcoin SHA-256d template, the node-reported regtest network and disabled merged mining are checked at startup. Remove the object and restart to disable it. Production rollout remains gated on mining and accounting qualification, independent human approval, fuzzing, load and multi-day soak evidence.

### Reproduce the host lifecycle test

Run from the [documented Ubuntu lab](../../scripts/test-lab/README.md) with its private .NET SDK on PATH. First run the build and managed interoperability commands above. Keep `MININGCORE_TEST_SV2_TOOLS` set to the absolute directory containing the locked tools.

```bash
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/sv2-listener.py \
  src/Miningcore/bin/Debug/net10.0 "$MININGCORE_TEST_SV2_TOOLS"
```

The fixture starts the actual Miningcore application, a disposable Bitcoin Core 31.1 node with 101 regtest blocks, and an isolated PostgreSQL database. It tests default-disabled startup without the helper, collision and invalid-credential rollback, V1 subscription, wrong and correct authority verification, encrypted setup rejection, shutdown with a partial handshake, child reaping, same-port restart and continued V1 service after the helper exits.

## Standard mining channels on regtest

Set `standardChannels` to `true` inside the enabled `experimentalSv2` object. Configure PostgreSQL persistence, select PPLNS with pool payments disabled, disable cluster payments, and omit outbound share relay. These checks restrict this experiment to local share accounting. To return to listener-only testing, remove `standardChannels` and restart.

The managed pool negotiates Mining Protocol version 2 with fixed block versions. A peer can request standard jobs and open channels with a Core-validated regtest address and an optional worker suffix of up to 64 ASCII letters, digits, hyphens or underscores. This address is a credit destination. The endpoint and device metadata convey no authority. The pool accepts empty descriptive metadata for compatibility with the pinned SRI device. Work selection, version rolling, extended channels, custom templates and payout processing are outside this phase.

Each channel gets an extranonce prefix from the shared V1 allocator and a random server-owned suffix. Miningcore builds the coinbase, Merkle root and candidate block from its own Bitcoin job. It sends a future `NewMiningJob` followed by `SetNewPrevHash` to activate it. A refreshed template retires the previous assignment. Channel IDs are process-wide and job lookup is scoped to the connection and channel. Each connection permits eight active channels, 32 lifetime open requests and 64 rejected submissions. Each channel retains up to 4,096 accepted proof keys through job changes. Exhaustion of the proof budget closes the connection and a reconnect receives new coinbase space.

The fixed channel target is `2^236 - 1` (about one share per million SHA-256d trials). The peer's maximum target must permit it. The pool checks the issued job, version, time, sequence and proof, and submits network-valid candidates through its existing Bitcoin Core path. Candidate credit uses the lower of the assigned and network difficulty. A positive response requires accounting admission. Each acknowledgement covers one accepted submission. The protocol's integer difficulty sum truncates sub-unit regtest work to zero, while the share recorder preserves fractional credit. An acknowledgement can precede a normal batched database flush. The fixture separately checks the recorded row.

### Reproduce the SRI mining test

Use the Ubuntu prerequisites above, a Rust toolchain compatible with the pinned application, and the Cap'n Proto compiler and development headers (`capnproto`, `libcapnp-dev` on Ubuntu). Build the unchanged upstream mining device from the application lockfile. Run these commands from the Miningcore checkout after building the helper and wire probe.

```bash
apps=$(mktemp -d)
git clone https://github.com/stratum-mining/sv2-apps.git "$apps"
git -C "$apps" checkout --detach b37785efcffb765beb7e41396291774bd2e9858f
cargo build --locked --release --manifest-path "$apps/Cargo.toml" \
  --target-dir "$apps/target" -p integration_tests_sv2 --bin mining_device
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/sv2-listener.py \
  src/Miningcore/bin/Debug/net10.0 "$MININGCORE_TEST_SV2_TOOLS" \
  --sri-device "$apps/target/release/mining_device"
```

The wire probe checks two channels, distinct Merkle roots, foreign job IDs, sequence reuse, fixed-version and time errors, and submission after channel closure. The independent SRI executable pins the newly issued authority, opens its own channel and mines across a tip change. The fixture requires two acknowledged submissions, a confirmed pool coinbase paying 50 regtest BTC, a matching persisted share and block for height 102, and zero recorded shares for the negative fixtures. Payout settlement, third-party firmware, long-running load and independent adversarial review remain open under issue #190.

## Live rotation and health

The host can call `InspectCredentialsAsync` through the inherited control pipe. A regular check returns the admission flag and certificate expiry. A forced check reloads both files immediately. The worker also re-reads both paths on the first new handshake or health inspection after 30 seconds. Each handshake checks UTC validity even inside that cache window. An invalid pair on reload removes the cached identity and blocks new handshakes. Established sessions keep their own directional cipher states.

Prepare and verify the replacement in the same protected directory. Install the two files at the configured paths with same-filesystem renames and issue a forced credential inspection. Confirm the admission flag and expected UTC expiry, then perform a fresh trusted-client handshake. A request between renames can see a mismatched pair and be refused. A subsequent forced check admits the fully installed valid pair. Alert on a false admission flag, absent expiry or insufficient validity for the next scheduled rotation. The preview exposes health to the owning test host. Production metric export and alert delivery still need qualification.

For a failed planned rotation, reinstall the previous *trusted and unexpired* pair and force a fresh check. For suspected compromise, stop the worker and close its sockets to terminate established sessions. Replace the keypair and certificate before restart and distribute a new authority pin out of band if the signing key was exposed. Offline custody requires separate accounts or machines and controlled transfer of public material. The signer executable and authority file belong only in the offline signing environment for issuance. Keep private secrets and raw IPC records out of logs and crash reports.
