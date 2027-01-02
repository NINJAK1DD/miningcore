# Miningcore documentation

Start with the guide that matches the task. The root [README](../README.md) introduces Miningcore and
contains the shortest installation path; the documents below hold the operational detail.

If Miningcore is already failing or behaving unexpectedly, start with
[Troubleshooting](troubleshooting.md). It maps symptoms to safe first checks and then links to the
authoritative recovery procedure. Do not begin an accounting incident by editing PostgreSQL,
wallet balances or recovery files.

## Running a pool

| Task | Guide |
| --- | --- |
| Pause wallet batches across a PostgreSQL database | [Emergency wallet stop](emergency-wallet-stop.md) |
| Install, upgrade or roll back a release | [Release installation](releases.md) |
| Prepare v0.4.0-rc.4, migrate from RC.3 or verify production soak | [RC.4 operator checklist](upgrade-v0.4.0-rc.4.md) |
| Prepare v0.4.0-rc.3 or upgrade from RC.2 or earlier | [RC.3 operator checklist](upgrade-v0.4.0-rc.3.md) |
| Prepare v0.4.0-rc.2 or upgrade from RC.1/stable | [RC.2 operator checklist](upgrade-v0.4.0-rc.2.md) |
| Prepare v0.4.0-rc.1 or upgrade an existing v0.3.0 pool | [RC.1 upgrade and commissioning](upgrade-v0.4.0-rc.1.md) |
| Check Linux CPU requirements or investigate native SIGILL | [Native CPU portability](native-cpu-portability.md) |
| Order a local PostgreSQL service safely with Miningcore under systemd | [systemd PostgreSQL ordering](systemd-postgresql-ordering.md) |
| Choose a ready-to-edit pool or relay topology | [Example configurations](../examples/README.md) |
| Configure pools, logging and recovery storage | [Configuration](configuration.md) |
| Enable Pearl, connect miners and troubleshoot | [Pearl pool operator guide](pearl-pool-guide.md) |
| Understand Pearl proofs, protocol and validation | [Pearl technical reference](pearl-development.md) |
| Configure administrative email and Pushover alerts | [Notification activation](notifications.md) |
| Operate and monitor a production service | [Operator handbook](operations.md) |
| Diagnose startup, mining, payout or storage problems | [Troubleshooting](troubleshooting.md) |
| Set up, back up, migrate or recover PostgreSQL | [Database and recovery](database.md) |
| Check public-schema privileges before enabling restricted logins | [Operator schema preflight](operator-schema-privileges.md) |
| Authenticate PostgreSQL TLS and migrate legacy flags | [PostgreSQL TLS policy](postgres-tls.md) |
| Verify daemon HTTPS/WSS certificates and provision private CA trust | [Daemon RPC TLS](rpc-tls.md) |
| Protect and rotate a Warthog payout wallet key after possible exposure | [Warthog wallet key security](warthog-wallet-key-security.md) |
| Configure PostgreSQL command timeouts and migrate explicit zero | [PostgreSQL command timeout policy](postgres-command-timeout.md) |
| Prepare a v0.2.1-or-earlier/pre-PR #135 database for default Bitcoin direct-coinbase SOLO | [Direct-SOLO database migration](bitcoin-direct-solo.md#database-migration) |
| Migrate an existing .NET 6 deployment | [.NET 6 to .NET 10 migration](dotnet-6-to-10-migration.md) |

## Features and interfaces

| Task | Guide |
| --- | --- |
| Use REST, WebSocket events, metrics or administration | [API and monitoring](api.md) |
| Provision and rotate administrative credentials | [Administrative API security](admin-api-security.md) |
| Interpret safe daemon error logs and payout alerts | [RPC consumer diagnostics](rpc-consumer-diagnostics.md) |
| Review shared HTTP daemon error formats and preserved error codes | [Daemon error compatibility](rpc-daemon-error-compatibility.md) |
| Review Xelis target arithmetic, input limits and daemon validation | [Xelis difficulty targets](xelis-target-validation.md) |
| Interpret safe miner transport and rejection logs | [Stratum diagnostics](stratum-diagnostics.md) |
| Bound reconnect churn and size shared-address/proxy startup allowances | [Stratum connection admission](stratum-connection-admission.md) |
| Review VarDiff clock corrections, lifecycle and validation | [Monotonic VarDiff timing](vardiff-monotonic.md) |
| Review in-flight difficulty expiry, original proof credit and job IDs | [Issued difficulty and grace](difficulty-assignment-grace.md) |
| Enforce client bans without automatically banning shared proxies | [Stratum ban attribution](stratum-ban-attribution.md) |
| Deploy distributed Stratum/recorder roles | [Share relays](share-relays.md) |
| Pay canonical Bitcoin SOLO miners directly in the coinbase | [Bitcoin direct-coinbase SOLO](bitcoin-direct-solo.md) |
| Opt in to direct finder outputs on standalone Bitcoin Cash SOLO | [BCH cutover, verification and rollback](bitcoin-cash-direct-solo.md) |
| Verify custodial coinbase confirmation thresholds and settlement evidence | [Custodial confirmation policy](custodial-confirmation-policy.md) |
| Inspect custodial handler routing, upstream repositories and compatibility evidence | [Custodial source compatibility](custodial-source-compatibility.md) |
| Configure and operate Bitcoin-family PPS | [PPS](pps.md) |
| Activate exact PPS arithmetic while preserving legacy liabilities | [PPS arithmetic migration](pps-arithmetic-migration.md) |
| Configure Litecoin–Dogecoin merged mining | [Merged mining](merged-mining-litecoin-dogecoin.md) |
| Preserve pooled liabilities and check temporary Zano startup restrictions | [Zano SOLO cutover](zano-solo.md) |
| Configure and commission DigiByte direct mining | [DigiByte](digibyte.md) |
| Configure the separate Bitcoin BLAKE2b header-v2 chain | [Bitcoin BLAKE2b](bitcoin-blake2b.md) |
| Review the Knots 29.4.3 rolling maturity/RPC upgrade and DATUM handoff | [Knots 29.4.3 compatibility review](bitcoin-blake2b-knots-29.4.3-review.md) |
| Inspect historical Knots 29.4.2 validation provenance | [Historical 29.4.2 review](bitcoin-blake2b-knots-29.4.2-review.md) |
| Review Scrypt daemon/template provenance | [Scrypt coin definitions](scrypt-coin-definitions.md) |
| Review Bitcoin-family BIP310 mask safety | [Version rolling](version-rolling.md) |
| Preserve outstanding work when miners or proxies repeat subscribe | [Bitcoin subscription policy](bitcoin-subscription-policy.md) |
| Review duplicate-subscription baseline, lab evidence and review dispositions | [Subscription validation record](bitcoin-subscription-validation.md) |
| Reproduce Alephium exact-target validation against an isolated live node | [Alephium devnet validation](alephium-devnet-validation.md) |
| Review the daemon-backed merged-mining evidence | [Regtest validation record](merged-mining-regtest-validation.md) |
| Review dated production evidence and outstanding gates | [Mainnet validation record](mainnet-validation.md) |

## Dependencies and licensing

- [Dependency security decisions](dependency-security.md)
- [Lucky Penny licence-key configuration](lucky-penny-licence.md)

## Maintainers and release assurance

| Task | Guide |
| --- | --- |
| Build, package and publish a release | [Maintainer release procedure](releases.md#maintainer-release-procedure) |
| Reproduce cold/warm source-image builds and bounded dependency acquisition | [Source container validation](source-container-validation.md) |
| Review dependency and licence decisions | [Dependency security](dependency-security.md) |
| Review reproducible daemon-backed evidence | [Regtest validation record](merged-mining-regtest-validation.md) |
| Review dated production evidence | [Mainnet validation record](mainnet-validation.md) |
| Maintain deadline-sensitive test isolation | [Integration deadline scheduling](integration-deadline-tests.md) |
| Maintain payout retry-contention coverage | [Payout persistence tests](payout-persistence-tests.md) |
| Review Bitcoin-family notification ownership and regression coverage | [Job notification snapshots](bitcoin-job-notifications.md) |
| Review Bitcoin-family response failures and reconnect behavior | [Response publication policy](bitcoin-response-publication.md) |
| Review non-Bitcoin candidate credit and assignment ceilings | [Non-Bitcoin candidate accounting](non-bitcoin-candidate-credit.md) |
| Review Bitcoin minimum-difficulty negotiation and work publication | [Minimum-difficulty configuration](bitcoin-minimum-difficulty.md) |

The machine-readable configuration reference is
[`src/Miningcore/config.schema.json`](../src/Miningcore/config.schema.json), and the maintained
starting configuration is [`config.example.json`](../config.example.json). Release-specific changes
that affect operators are recorded at the beginning of the [release guide](releases.md).
