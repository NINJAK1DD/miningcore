# Miningcore SV2 transport

The offline signing utility and frame codec are under development for Bitcoin SHA-256d. The current qualified credential platform is Linux. The Miningcore pool does not yet expose these routines through a listener.

## Keys and certificates

Use a private working directory owned by the account performing each operation (mode 0700, with protected parent directories). Use versioned filenames for rotation. Private files are created with mode 0600. The CLI disables Linux process dumps before touching key material and refuses to overwrite an existing credential.

1. On the **offline authority host**, run `miningcore-sv2-key generate authority.key`. Preserve the authority secret offline and publish the printed Base58Check authority public key over your trusted operator channel.
2. On the **online server**, run `miningcore-sv2-key generate server-1.key`. Transfer its printed x-only public key hex to the offline signer. Keep the server secret on the online host.
3. On the offline host, run `miningcore-sv2-key issue authority.key SERVER_PUBLIC_HEX FROM_UNIX UNTIL_UNIX server-1.cert`. The two timestamps are unsigned UTC Unix seconds. Transfer only the resulting 74-byte certificate to the service account.
4. On the server, run `miningcore-sv2-key verify server-1.key server-1.cert AUTHORITY_BASE58CHECK`. Verification checks exact lengths, file permissions, signature, certificate version, key binding and the current time. Every new responder also checks its certificate validity. Its expiry is available as a UTC Unix timestamp.

For rotation, create a second server key and obtain a new certificate from the same authority with an overlapping validity window. Verify it before selecting it for new sessions. Keep the first pair available through its planned overlap only if both files are still trusted and the certificate remains valid. If a server key is compromised, remove it from service and close its existing sessions. Previously issued certificates remain usable by holders of the compromised key until they expire. Changing the authority requires miners and translators to install the new trusted public key explicitly.

## Build and test

```bash
cargo test --release --locked --manifest-path src/Miningcore.StratumV2/Cargo.toml
cargo build --release --locked --manifest-path src/Miningcore.StratumV2/Cargo.toml
```

The `noise_sv2` dependency is fixed at the approved upstream merge that accepts pre-issued certificates. The released client used by the [compatibility lab](../../docs/stratum-v2-design.md) remains pinned separately. A server never supplies the offline signing secret to the responder constructor.
