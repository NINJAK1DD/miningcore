# Offline server identity for Stratum V2

`sv2-server-identity` verifies an offline-issued Stratum V2 server certificate and constructs a fresh SRI Noise responder for each connection. `sv2-cert` provisions the two keys and issues certificates. The Rust library depends on SRI and Rust crates only. It can be consumed without the Miningcore application, IPC protocol, database, or a mining account. It is experimental source code under the [MIT license](LICENSE).

## Upstream integration record

There are **zero local patches to SRI**. Cargo builds the original `noise_sv2` source at upstream merge `8228904217e51d8a1d06e2640f98cba5c71c22e9` (manifest version 3.0.0). The SRI maintainers reviewed that merge. Their approval concerns the upstream change. The downstream provisioning policy, adapter and eventual Miningcore release each need their own review. [Upstream change and discussion](https://github.com/stratum-mining/stratum/pull/2497)

| Boundary | Upstream behavior | Downstream responsibility |
| --- | --- | --- |
| Issuance | `SignatureNoiseMessage::sign` signs version, validity interval and x-only server public key with Schnorr | Offline CLI accepts server public information, checks the interval and installs the fixed-size certificate at a new path |
| Configuration | `Responder::from_certificate` accepts a static keypair and supplied certificate without validating their relationship | `ServerIdentity::from_parts` verifies format version, strict local validity and the signature over the actual server public key using the configured authority |
| Handshake | SRI generates fresh ephemeral material, performs EllSwift key agreement, binds the transcript and initializes directional AEAD states | `ServerIdentity::responder(now)` rechecks expiry for every new connection and returns the upstream responder |
| Session and mining | The reusable crate ends at responder construction | The separate Miningcore adapter owns inherited pipes, deadlines, accounting admission and channel policy as those capabilities are integrated |

Protocol authority keys use Base58Check over the two-byte little-endian prefix `01 00` and the 32-byte x-only public key. Version 0 certificates are 74 bytes on the handshake wire. The certificate signature binds the static key despite the static key being sent separately during the handshake. The transport is `Noise_NX_Secp256k1+EllSwift_ChaChaPoly_SHA256`. All signature, handshake and AEAD operations use upstream implementations. The pool verifies the configured certificate at load and requires its local time to be within the inclusive validity bounds whenever a new session starts. The qualified released client permits ten seconds of clock leeway. [Pinned security specification, §§4.5–4.7](https://github.com/stratum-mining/sv2-spec/blob/c972f874d79c6d2410fff820dceedfa19b99598b/04-Protocol-Security.md)

## Integrating another application

Use the crate as a path dependency or select its package from this Git repository at an immutable revision. Supply a trusted authority independently of the connection. For a secret-store deployment, load the static keypair and the exact serialized certificate through the application's credential provider, then call `ServerIdentity::from_parts(keypair, certificate_bytes, authority_xonly, now)`. The alternative `ServerIdentity::load` opens protected files. Check `expires_at()` for monitoring and call `responder(now)` for each connection. The explicit UTC Unix timestamp makes validity boundaries testable. Callers must obtain it from a trusted local clock.

The CLI workflow and rotation procedure are in the [transport guide](../README.md). Only the signer receives the authority private key. The server requires its own private key, the public certificate and the trusted authority public key. Never send the server private key to the signer. Unix file loading checks the opened descriptor's type, ownership and permission bits, forbids a final symlink and reads an exact length. Use a protected parent directory to prevent path substitution. The qualified Linux CLI disables process dumps and writes credentials without overwriting existing files. The process still needs access to its online secret in memory. An HSM integration that cannot export the online static key would need an upstream-compatible key-agreement interface.

## Trust and review limits

A verified certificate authenticates the server to a client that pins the correct authority. It does not authenticate a miner or prove ownership of a payout address. A compromised online server can impersonate that server while its static key and certificate are valid. Offline custody keeps the signing key out of the server process. A compromised signer can issue additional certificates. Distribution of the authority key, secure time, backup custody and retirement of compromised keys remain operator responsibilities. Existing sessions require explicit termination during emergency rotation. The protocol provides no online certificate-revocation lookup in this integration.

The dependency manifest pins the authority encoding library, secp256k1 bindings, temporary-file installer, zeroization and Rust OS bindings. The [workspace lock](../Cargo.lock) records the complete resolution. SRI uses MIT OR Apache-2.0. The `secp256k1` Rust bindings and `bitcoin_hashes` declare CC0-1.0; preserve the vendored libsecp256k1 license and notices as well. `bs58`, `tempfile` and `zeroize` offer MIT/Apache licensing. `rustix` also offers Apache with the LLVM exception. The tree includes BSD-3-Clause code. Inspect the license texts, bundled native sources and notices for the actual target before distributing binaries. The external GPLv2 CPU miner is a separate lab executable. The locked source tests and upstream review do not confer independent security approval on a built artifact.

## Reproduce the evidence

From a checkout, the first command runs just the reusable crate's tests on Linux. The second runs the independently pinned released-client compatibility tests. The third lists the exact graph and declared licenses for the target.

```bash
cargo test --release --locked --manifest-path src/Miningcore.StratumV2/server-identity/Cargo.toml
cargo test --release --locked --manifest-path scripts/test-lab/sv2-wire/Cargo.toml
cargo metadata --locked --format-version 1 --filter-platform x86_64-unknown-linux-gnu --manifest-path src/Miningcore.StratumV2/Cargo.toml
```

[Credential tests](tests/credentials.rs) exercise offline/online separation, exact lengths, file permissions, key and certificate mismatches, no-overwrite behavior, expiry and the specification's public-key vector. [Cross-version tests](../../../scripts/test-lab/sv2-wire/tests/offline_certificate.rs) exercise released-client verification and fresh sessions across the two upstream pins. The [host, IPC and live lab procedures](../README.md) exercise the wider system separately.

For an upstream proposal, extract the generic certificate validation or CLI component and its credential tests. Keep Miningcore process management, financial policy and service configuration downstream. Any proposed change to SRI's certificate or responder API should identify the exact upstream base and include a protocol rationale and interoperability vector for maintainer review. No upstream submission has been made.

## Upstream verification on 2026-12-01

SRI closed [issue 2437](https://github.com/stratum-mining/stratum/issues/2437) through approved [PR 2497](https://github.com/stratum-mining/stratum/pull/2497) on November 25. At the time of the check, `main` was 17 commits ahead at `a4f6a52c32ed087486c8f47cf4737abcc799f876`. The comparison contained no changes under `sv2/noise-sv2`. Both native pre-issued constructors take a static keypair and the signed certificate. The RNG variant permits an explicit random source. The transport uses the default secure randomness. [Pinned responder](https://github.com/stratum-mining/stratum/blob/8228904217e51d8a1d06e2640f98cba5c71c22e9/sv2/noise-sv2/src/responder.rs) · [Subsequent commits](https://github.com/stratum-mining/stratum/compare/8228904217e51d8a1d06e2640f98cba5c71c22e9...a4f6a52c32ed087486c8f47cf4737abcc799f876)

The published `noise_sv2` version was 2.1.0, crate SHA-256 `4203061a5fdb8edc19f2e8d0208c8784d89290f6ad2b2839b3af253394d13ebf`. It lacks the pre-issued constructor. The upstream GitHub release v1.13.0 predates the merge. The preview locks the original 3.0.0 git source and retains the separate released initiator lock. The 3.0 API consumes the responder for its handshake, keeps transport ciphers directional and requires the verification key for the pinned initiator. The peer and server run in separate processes, so Cargo type and codec major versions need not match across the wire. Retest both lockfiles, all rejected-credential cases and a real peer before updating either pin. [Registry history](https://crates.io/crates/noise_sv2/versions) · [SRI releases](https://github.com/stratum-mining/stratum/releases) · [Pinned Noise tests and implementation](https://github.com/stratum-mining/stratum/tree/8228904217e51d8a1d06e2640f98cba5c71c22e9/sv2/noise-sv2)

The companion applications adopted the same SRI revision in approved [sv2-apps PR 993](https://github.com/stratum-mining/sv2-apps/pull/993), merge `c5b462aad5f014bfe58337b8668721dffe1573d1`. Its certificate CLI generates or receives a private static key at the signing host. The Miningcore provisioning policy keeps the server key on its own host and gives the signer only the public key. Both issuers delegate the signature operation to SRI. The application stores the 74 certificate bytes as Base58Check text for TOML or environment files. This transport loads those 74 bytes directly. SRI's `inspect-certificate` displays dates and version. Signature verification also requires the pinned authority and the server key. The released apps v0.9.2 predate this change. [Companion issuer](https://github.com/stratum-mining/sv2-apps/blob/c5b462aad5f014bfe58337b8668721dffe1573d1/stratum-apps/src/bin/sv2-certificate.rs)

[Spec PR 234](https://github.com/stratum-mining/sv2-spec/pull/234) remained open and required review at head `a0a32bd30aededfd3698bf7fedd9511e7f9e10d9`. Its operational rotation proposal does not change the pinned wire format. Upstream tracks [certificate rejection diagnostics](https://github.com/stratum-mining/stratum/issues/2425), [fallible allocation](https://github.com/stratum-mining/stratum/issues/2514) and [fuzz coverage](https://github.com/stratum-mining/stratum/issues/1993). Use bounded local allocations and generic peer rejection. Keep deployment keys out of examples, pin the public authority independently, verify permissions on open file descriptors and generate fresh lab keys. These choices address risks tracked in the upstream [example-secret](https://github.com/stratum-mining/sv2-apps/issues/784) and [file-permissions](https://github.com/stratum-mining/sv2-apps/issues/834) reports.

### Dependency and interoperability evidence

All 27 unmodified upstream Noise tests passed under `cargo test --locked --release -p noise_sv2` at the pinned SRI commit. For the preview, RustSec flagged a transitive xattr API in rustix 1.1.4. The credential code uses file flags, process ownership and dump protection. No xattr caller was identified in the adapter. The local assessment is Low for these call sites. Pinning 1.1.6 removes the affected version. Reproduce the lockfile audit with cargo-audit 0.23.0 and advisory database commit `8b46c1ad6c00f8bf237b4b12a64652364eb3b2e8`, then repeat with current advisories before release. Independent findings and dispositions belong to the exact release candidate review. [RUSTSEC-2026-0486](https://rustsec.org/advisories/RUSTSEC-2026-0486.html)

The following Linux test requires the real companion executable. It inspects a locally issued certificate with SRI, then verifies an SRI-issued certificate with the downstream loader and checks its expiry and authority binding. All credentials are disposable. Run from the Miningcore checkout with the companion repository in a separate directory.

```bash
git clone https://github.com/stratum-mining/sv2-apps.git "$lab/sv2-apps"
git -C "$lab/sv2-apps" checkout --detach c5b462aad5f014bfe58337b8668721dffe1573d1
cargo build --locked --release --manifest-path "$lab/sv2-apps/Cargo.toml" -p stratum-apps --features cli --bin sv2-certificate --target-dir "$lab/peer-target"
MININGCORE_TEST_SV2_CERTIFICATE="$lab/peer-target/release/sv2-certificate" cargo test --release --locked --manifest-path src/Miningcore.StratumV2/server-identity/Cargo.toml --test sri_issuer -- --ignored
```
