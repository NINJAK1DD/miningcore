# Bitcoin Stratum V2 design and compatibility baseline

The experimental Miningcore regtest listener supports authenticated transport and opt-in standard channels for pool-issued Bitcoin jobs. The reference topology below uses the SRI pool. A separate [Miningcore interoperability procedure](../src/Miningcore.StratumV2/README.md#reproduce-the-sri-mining-test) runs the upstream SRI mining device against Miningcore and verifies the credited share and accepted Bitcoin block. The delivery and production gates are tracked in [issue 190](https://github.com/NINJAK1DD/miningcore/issues/190).

The [experimental transport guide](../src/Miningcore.StratumV2/README.md) describes the source preview. The [standalone certificate library](../src/Miningcore.StratumV2/server-identity/README.md) includes the upstream integration record, licensing, trust model and reusable APIs.

## Compatibility record

| Component | Immutable source | License / evidence |
| --- | --- | --- |
| Miningcore | [dev baseline](https://github.com/NINJAK1DD/miningcore/tree/8dc11d24a91b18e2cdc8ac3a6ada7e0ada91a5b1) | Existing listener reservation, response gating, candidate preparation and share admission |
| Protocol | [SV2 specification](https://github.com/stratum-mining/sv2-spec/tree/c972f874d79c6d2410fff820dceedfa19b99598b) | Repository includes CC0-1.0 and BSD-3-Clause license texts. Protocol version 2, certificate version 0, public key encoding version 1 |
| Libraries | [SRI protocol libraries](https://github.com/stratum-mining/stratum/tree/88c2ba38b19ed5657664e75067781ede75e55eb4) | MIT OR Apache-2.0 for the selected SRI crates. Revision from the crates' published VCS metadata |
| Applications | [SRI v0.9.2](https://github.com/stratum-mining/sv2-apps/tree/b37785efcffb765beb7e41396291774bd2e9858f) | MIT OR Apache-2.0 for pool and translator. Upstream Cargo.lock SHA-256 `7238e815dd57ed9d230d4c775033feb0a650289b097b2a69bfb90c82cb36b943` |
| V1 miner | [cpuminer v2.5.1](https://github.com/stratum-mining/cpuminer/tree/5f02105940edb61144c09a7eb960bba04a10d5b7) | GPLv2, lab executable. Release asset hash locally measured. Independent hardware/firmware coverage remains open |
| Node | [Bitcoin Core v31.1](https://github.com/bitcoin/bitcoin/tree/9be056a8a72b624dae9623b2f7bded92c2a21c91) | MIT, with third-party notices. Lab x86-64 archive SHA-256 `b80d9c3e04da78fb6f0569685673418cf686fadba9042d926d13fb87ff503f9e` |
| Future miner-side TP fixture | [sv2-tp v1.1.2](https://github.com/stratum-mining/sv2-tp/tree/b0b1833e7c250e7560430cd27872fce274a68619) | MIT, upstream SRI test pin. x86-64 Linux archive SHA-256 `927e9a4dc985fe1ad747feca5f1736198d18c138ba46787cdcb8013bf547b57f`. Two-JDC topology awaits verification |

The upstream application lock selects `stratum-core 0.7.0`, `noise_sv2 2.1.0`, `codec_sv2 8.0.0`, `framing_sv2 9.0.0`, `binary_sv2 8.0.0`, `common_messages_sv2 10.0.0` and `mining_sv2 13.0.0`. The released-client wire probe's [Cargo.lock](../scripts/test-lab/sv2-wire/Cargo.lock) records its registry dependencies plus the exact Git revision of the offline responder used by the compatibility tests. Every registry name, version and checksum in that lock was compared with the upstream application lock. The [lab runner](../scripts/test-lab/sv2-reference.py) checks the three release archives and both installed Core executables before starting them. Upstream tests select Core 31.0 for their v31 IPC path, and default to 32.1. The local run specifically exercised Core 31.1 with the v31 adapter.

### Reproduce the reference result

Use the ordinary user in the [documented Ubuntu lab](../scripts/test-lab/README.md), Python 3.11+ with `cryptography`, and Cargo. From a Linux checkout run the following. All binaries and downloaded archives stay in the lab.

```bash
assets=$(mktemp -d)
release=https://github.com/stratum-mining/sv2-apps/releases/download/v0.9.2
for role in pool miner; do
  file="$role-apps-x86_64-unknown-linux-musl.tar.gz"
  curl -fLsS "$release/$file" -o "$assets/$file" || exit 1
done
file=pooler-cpuminer-2.5.1-linux-x86_64.tar.gz
curl -fLsS "https://github.com/stratum-mining/cpuminer/releases/download/v2.5.1/$file" -o "$assets/$file" || exit 1
cargo test --release --locked --target-dir "$assets/target" --manifest-path scripts/test-lab/sv2-wire/Cargo.toml
cargo build --release --locked --target-dir "$assets/target" --manifest-path scripts/test-lab/sv2-wire/Cargo.toml
python3 -B scripts/test-lab/sv2-reference.py "$assets" "$assets/target/release/sv2-wire-check"
```

On WSL2 Ubuntu x86-64 the wrong authority produced a certificate verification error. A new session with the correct authority received the expected authenticated `SetupConnection.Success`. A separate cpuminer connected over V1 to the translator, which opened a secure connection to the reference pool. Core accepted block 102 with the test pool tag and exactly 50 BTC to the designated script. One run yielded regtest block hash (double SHA-256) `000033da4e2ff896ec9607774b52998a69da8e35888d0e8b169e41d8def3a9ff`. Each run uses a fresh authority, wallet, data directory and ports. After height 101 only the external miner can advance the isolated chain. The block hash varies.

The [wire probe](../scripts/test-lab/sv2-wire/src/main.rs) fixes the standard-device setup header to `000000280000`. The body contains protocol 0, version range 2–2, flags 1, loopback host, the assigned little-endian port, vendor `Miningcore`, hardware `wire`, firmware `1` and an empty device identifier. The verified response is `000001060000 020000000000` before encryption. Header and payload are separately authenticated. The two handshake acts contain 64 and 234 bytes. A six-byte header takes 22 bytes on the encrypted link. A full payload chunk contains 65,519 plaintext bytes plus a 16-byte tag. Golden ciphertext requires a dedicated deterministic vector. Capturing keys from live sessions would compromise their confidentiality.

## Architecture decision

Select a supervised Rust process using the pinned SRI libraries for protocol framing and Noise. Miningcore reserves and accepts each socket, applies address admission and owns work and accounting. It exchanges bounded records with its own child using inherited anonymous pipes. This permits implementation on the existing .NET host without exposing a network or filesystem IPC listener.

| Option | Maintenance and interoperability | Isolation, latency and packaging |
| --- | --- | --- |
| Managed orchestration and managed crypto wrappers | Would require implementing and auditing SV2 transcript sequencing, EllSwift encoding integration, certificate handling and cipher direction against the pinned peers | Avoids an IPC hop. Managed parsing and native primitives would execute in the pool process. Requires compatible secp256k1 builds for each target |
| Narrow Rust/SRI FFI | Reuses the tested peer libraries. Adds a versioned ABI, pinned buffer ownership and panic containment at every export | In-process calls suit low latency. Invalid memory access or a native abort can stop all hosted pools. Requires native library packaging and symbol/architecture tests |
| Supervised Rust/SRI process | Reuses the peer libraries and has an independently replaceable executable and versioned message contract | Process failure can close its sessions while the managed host reconciles work. Requires one executable per release target and an IPC latency budget |

For an order-of-magnitude IPC check on the lab's Ryzen 9 5950X (32 logical CPUs, WSL2 kernel 6.18.58.1), a Python parent wrote and flushed 64 bytes through an inherited pipe to a child that read exactly 64 bytes and echoed and flushed them through stdout. After 100 warmups, 10,000 sequential round trips measured p50 34.05 µs, p95 70.76 µs, p99 113.64 µs. This includes scheduling and interpreter overhead on that machine. Release measurements must include parsing, queueing, work validation and accounting under concurrent mixed V1/V2 traffic.

### Trust boundary and failure handling

* The parent launches a package-owned executable by absolute path with a minimal environment, restrictive service identity and only its intended pipe handles. It rejects a major-version mismatch before accepting SV2 connections. The child has no database, wallet RPC, payout credentials or normal share acknowledgement authority. Its compromise can expose online session material and interrupt service. Same-user process separation alone cannot defend against host compromise.
* IPC v1 records carry a bounded length, type, process generation, parent-issued connection handle and request correlation. The parent allocates identifiers, validates length and state before dispatch, and binds callbacks to the live generation. Keep opaque encrypted bytes separate from decoded channel requests. The protocol driver receives explicit admitted/rejected outcomes. Neither a submitted hashrate nor a helper-provided work sum can credit a balance.
* Route accepted peer bytes and outbound ciphertext via bounded queues. One reader and one writer own each session's direction-specific cipher state. Enforce independent encrypted header authentication before calculating chunk sizes. Close on failed authentication, exhaustion, split EOF or invalid state. Handle negotiated TLVs and channel-routing bits per the pinned spec.
* On helper EOF, timeout, malformed IPC, version mismatch or restart, revoke its entire generation, retire its jobs, stop its listeners from issuing new work and close affected peers. Drain admitted shares and replay prepared candidates using existing recovery. Drop unadmitted requests. Back off restarts, establish fresh sessions and never transfer cipher state. A process-wide persistence fail-stop still suppresses all affected protocols' success responses.
* Reserve separate V1 and V2 sockets through `StratumListenerReservationCoordinator`. The design excludes PROXY preambles and protocol detection on V2. A translator protects only the translator-to-pool hop. Anyone on a plaintext V1 device-to-translator segment can observe or change that traffic. Place that segment on a trusted network and publish the authority key over a trusted operator channel.
* `noise_sv2::Responder` at this pin accepts the authority **private** key and signs during the handshake. Its public API has no pre-signed certificate constructor. The lab uses a disposable authority. Use an offline production authority and pre-signed server certificates. SRI merged a [pre-issued certificate constructor](https://github.com/stratum-mining/stratum/pull/2497) after the published 2.1.0 crate. The [cross-version lab tests](../scripts/test-lab/sv2-wire/tests/offline_certificate.rs) exercise that approved upstream merge at `8228904217e51d8a1d06e2640f98cba5c71c22e9` with the released initiator. They verify two fresh encrypted sessions with one pre-issued certificate and reject mismatched keys, a changed signature, an unsupported certificate version and times outside the validity window. The production integration must also validate the certificate against both keys before accepting connections and exercise rotation. The crate's initiator permits ten seconds of clock leeway; make the boundary explicit in certificate tests. Require the authority on the initiator and redact all key material, ciphertext and identity labels from diagnostics and crashes.
* Treat keys, payout scripts, validation CPU, job IDs and queue capacity as separate assets. Remote peers can occupy sockets before authentication. An authenticated proxy can open many channels or misattribute workers. A custom job can carry expensive transactions or misstate its fees. Enforce budgets before allocating work, bind jobs to a principal and validate consensus and payouts with the node. Residual risks include withholding valid solutions, compromised endpoints and traffic analysis.

## Capability and payout gates

| Path | Required proof before enabling |
| --- | --- |
| Standard and header-only | `OpenStandardMiningChannel`, initial future `NewMiningJob`, previous-hash activation and `SubmitSharesStandard`; header-only clients always receive standard jobs |
| Extended and groups | `OpenExtendedMiningChannel`, disjoint extranonce prefixes and `NewExtendedMiningJob`; route group updates only to compatible channel members. Freeze an active job's target through later target updates |
| Direct-coinbase SOLO | Two payout principals, two immutable output contracts, exact fee/miner scripts and values including a witness block, replay after uncertain submission, no second wallet payment. Reject mixed-principal aggregation |
| Custodial SOLO | One admitted solution, correct account and maturity/orphan transition |
| PPLNS | Mixed V1/V2 share window around the block, exact credit once per proof |
| PROP | Concurrent channels and round transition, correct proportional settlement |
| PPS | Exact earned liability across target changes, retry and restart, independent of credited block rewards |
| Full-Template JDS | Two external JDCs on distinct valid transaction sets. Atomic token reservation per principal and template, bounded missing-transaction validation, matching approved coinbase and idempotent node/JDS/Mining solution reconciliation |

Standard channels have a regtest fixture for local share recording with payment processing disabled. The payout and extended-channel combinations above await qualification. Restrict startup to advertised, tested Bitcoin SHA-256d combinations. Exclude merged mining, other coins, Coinbase-only declarations and miner-selected work until their respective gates pass. Mining-only setup must reject required work selection with `unsupported-feature-flags` and the unsupported bit. SRI's reference pool implements custom work; copying its setup success flags would advertise an unavailable Miningcore capability. The full-template spec allows JDC-added outputs and reordering after allocation but requires consistent declared/custom outputs. Validate the final script/amount contract by identity and consensus transaction encoding. A blanket equality check against the pool's GBT transaction list would defeat work selection.

Extend `BitcoinJobManager.SubmitShareAsync` through a typed, protocol-independent work assignment and proof. Pin the pool, channel generation, target, extranonce space, authorized payout policy, header/version rules and job snapshot. A transport certificate authenticates the pool. A miner-supplied address claims a payout destination under the existing anonymous-address contract. Worker labels grant zero account-management permissions. Bind extended submissions to the channel principal and only group identical coinbase contracts.

Use `BitcoinJobManager`'s existing durable direct-candidate preparation and replay. Use `StratumServer.PublishShareAndAcknowledgeAsync`'s admission and response-gating contract for both protocols. A normal successful acknowledgement means the bounded, memory-resident accounting pipeline admitted the share. Emergency journaling and direct-candidate preparation have their existing stronger boundaries. Deduplicate identical proof headers across protocols and never include rejected/unadmitted work in batch count or sum. Reconcile uncertain RPC outcomes and lost responses before settlement.

## Initial budgets and release evidence

These are proposed ceilings for the first **regtest** qualification on the lab host. Lower configured limits always win. Apply the existing address/connection gate first. Revisit these numbers from measured saturation before enabling any production endpoint.

| Resource | First qualification budget |
| --- | --- |
| Startup | 5 s handshake, 5 s setup, 16 simultaneous expensive handshakes per pool, 32 cluster-wide |
| Established sessions | 256 per pool, 512 per cluster, up to 16 channels per connection, 1,024 channels per pool and 2,048 per cluster |
| Retained state | 16 jobs and 8 outstanding submissions per channel, 256 KiB queued writes per connection, 16 MiB per pool and 32 MiB cluster-wide |
| Read/write | 10 s for a complete in-progress message or write, 120 s established idle; absolute deadlines also bound drip-fed messages |
| Full-Template validation | Separate 2 workers per pool and 4 cluster-wide, 4 pending declarations per principal, 8 MiB per declaration and 32 MiB pending cluster-wide; bound counts and individual frame types separately |
| Load gate | 1,000 admitted submissions/s total across two pools, 256 connections and 1,024 active channels. Five days sustained, plus slow readers and bursts of 100 reconnects/s. Existing sessions must continue to receive jobs |
| Regression gate | Against the same V1 workload, p95 and p99 share acknowledgement and tip-to-job latency each within 10%; CPU per admitted proof within 15%; at most 256 MiB incremental steady-state RSS. Return to pre-storm occupancy within 30 s |

The accept-path report motivates a continuous fresh authority-verified connection during the five-day soak. At the selected application commit the accept path is in `pool/src/lib/channel_manager/mod.rs` and calls `accept_noise_connection`. Track healthy accepts alongside surviving established connections. The upstream token-retry report motivates racing missing-transaction completion and expiry against the same pending declaration. The selected JDS keeps pending state in its downstream handler. The production gate needs proof of exactly one authorization for the intended template after retries. Neither report supplies Miningcore test evidence. [Accept-path report](https://github.com/stratum-mining/sv2-apps/issues/391) and [token-retry report](https://github.com/stratum-mining/sv2-apps/issues/580).

Before shipping a helper, inventory its exact dependency graph and licenses, generate an SBOM, audit advisories, build each supported target from the lock, and verify packaged hashes and privileges. Re-run the wire, accounting, recovery, load and two-client JDS gates on dependency updates. Independent review must cover transcript integration, parsing, isolation and payout attribution. Ship disabled until the applicable phase passes; rollback stops new work and drains admitted work without a database downgrade.
