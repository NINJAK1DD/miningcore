# Miningcore SV2 transport

This experimental source preview contains the offline signing utility, authenticated frame codec, supervised worker and managed socket adapter for Bitcoin SHA-256d. The developer test explicitly opts in through an environment variable and uses loopback. The current qualified credential platform is Linux. The Miningcore pool does not yet expose these routines through a listener.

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

The managed test starts and owns a single process generation. Runtime listener reservation, production supervision and cluster-wide limits, channel authorization, mining jobs and settlement remain open. No installer or runtime image enables this experimental path. Independent human approval, fuzzing, sustained-load and multi-day soak qualification remain outstanding.
