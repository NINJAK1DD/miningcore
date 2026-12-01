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
