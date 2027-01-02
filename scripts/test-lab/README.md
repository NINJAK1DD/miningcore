# Persistent Ubuntu test lab

## Bitcoin Cash direct SOLO

Use the ordinary lab account on Linux x86-64 with the dependencies below,
including the pinned Core and Knots binaries. From the repository root:

```bash
source /opt/miningcore-test-lab/dotnet-env.sh
work=$(mktemp -d)
bash scripts/test-lab/install-bchn-regtest.sh "$work/bchn"
export MININGCORE_TEST_BCHN="$work/bchn/bin/bitcoind"
export MININGCORE_TEST_BLAKE2B_BITCOIND="$HOME/miningcore-test-lab/knots/bin/bitcoind"
bash scripts/test-lab/run-tests.sh
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario prefix
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario lost-reply
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario lost-side
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario header-only
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario outage
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario recovery
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario cutover
for scenario in normal header-only lost-reply recovery cutover; do
  bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario "$scenario" --large-block || exit 1
done
sha256sum build/test-lab/ubuntu-test-lab.trx
```

The installer checks the BCHN 29.2.0 tarball against the pinned SHA-256
before extracting only the CLI and daemon. Keep Core and BCHN on distinct
paths. Require a passed (not skipped) `CashDirect_FeeBearingBlockAndReorg`
with both daemons configured. Check the inactive BCHN block and transaction
depths (-1 and 0 respectively), inconsistent reads before and after replay,
preservation of pending and confirmed awards, orphaning and reactivation.
Require all six `CashDirect_MainnetJobCommitsMinimalHeightAndExactSplit`
cases. These decode synthetic jobs to check height encoding and output
amounts; they are not evidence of mainnet acceptance or a live fork test.
The wire test separately runs the Debug build
with a disposable database, synthetic wallets, no P2P listener and loopback
RPC and SV1 ports. It solves the fee-bearing job, compares outputs, restarts
in custodial mode and checks wallet balances and zero ledger payments.
On that restart the RPC relay requires a transaction-ID-only block lookup
followed by a block-scoped lookup of the exact coinbase and no resubmission.
To repeat the near-limit settlement with a 448 MiB managed heap limit, run
`DOTNET_GCHeapHardLimit=1C000000 bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-bch-direct.py --scenario normal --large-block`.
This limits the .NET heap, not total process memory.
Keep `BCH_LAB_HARDWARE_PORT` unset for all software tests. Each runs the
direct migration twice. The prefix scenario tests the same synthetic destination
with and without its network prefix across the custodial/direct transition.
The lost-reply scenario withholds a real BCHN reply,
checks the prepared payload byte for byte, kills only the disposable pool,
checks for a dead owner and no wallet batches, and exercises audited release
and replay. Count submissions across two restarts, including an inactive
branch and reconsideration in `lost-side`. The `header-only` case drops the
submission, delivers just the header and requires recovery without restart.
The outage scenario pauses RPC, simulates expiry, then withholds templates
across VarDiff and rebroadcast intervals. Verify refused reauthorization keeps
the first finder, accept its proof during the outage, then authorize the new
finder and verify both on-chain outputs against the original reservations. The
cutover scenario settles both kinds of block under one pool
ID and enables the disposable wallet only for historical liabilities. Both
cutover sizes run in CI. For each historical payee compare the 12-place
credit with the decoded output, debit and residual after rollback. In this
fixture the wallet truncates each payment to four decimal places; unlike
direct coinbase outputs, historical credits can include fractions of a
satoshi. Require one transaction and batch, a public payment record only
for the historical finder, and no wallet payment to the direct finder.
Record amounts by role, not wallet addresses.

Run the large-block cases with normal thread stack limits. They spend mature
regtest outputs in 40 signed transactions and require BCHN to accept a
3,800,000–3,900,000-byte block solved over SV1. A template alone is not
evidence: compare the accepted coinbase, fees and serialized block with
the direct reservation. Repeat with a missing body, a lost reply across
restart and a failed reservation recovered from the journal. In the cutover
case the **custodial** block is the large one; verify its historical wallet
payment separately from the next direct block. CI also runs the normal large solve.

The recovery scenario needs the matching PostgreSQL client tools including
`pg_dump` and `pg_restore`. It keeps payments paused, mines one pending block
and forces the next reservation into the real journal. With writers stopped,
it restores a logical dump to a separate database in the disposable cluster,
reloads backups of all three synthetic wallets and restores configuration,
journal and terminal witness at their original paths. It checks inventory,
ownership and wallet transactions, not just file hashes. The copy must refuse
the original journal. This is **not** approval to rebind a replacement ledger.
Wrong-chain and conflicting imports must also fail without consuming the
source. A PostgreSQL lock holds one importer until a second process is
refused. Verify one manifest, one archive, the exact block and zero ordinary
payments across direct and custodial restarts. The PostgreSQL integration
suite separately races active and stale outcomes on the same row.

Keep sanitized IDs and totals. Fixtures stop the processes and remove their
temporary data; after reviewing results discard only the private installer
directory created above. Never substitute production credentials or data.

For a separate physical run set `BCH_LAB_HARDWARE_PORT` to an unused
loopback port for the wire command. On an isolated lab network forward
**only** that SV1 port from the spare ASIC's address using a time-limited
bridge and firewall rule. Use the printed regtest login in an unused slot,
password `x`, SV1, difficulty 1024. Preserve and restore the original
selection and remove the bridge, rule and test slot even on failure. Require
two accepted sessions and matching decoded outputs. Record firmware and
measure VarDiff separately: the bridge test alone uses fixed difficulty.
Never publish RPC, PostgreSQL, admin endpoints or private configuration.

Keep these reproducibility tools in source control and source archives, not in production
binary packages or runtime images. Release CI runs
`scripts/release/verify-production-contents.py` against both Ubuntu archives and every
layer of the source-built and packaged runtime images. The standalone Docker Hub workflow
also checks its local image before manual publication. Both publishers build the final candidate
into a digest-pinned registry bound only to the runner's `127.0.0.1`, with ephemeral storage.
`publish-verified-image.py` pulls the private digest, inspects every linux/amd64 layer, refuses
additional runtime platforms, and only then copies the complete index to the public destination.
Skopeo preserves every digest, provenance and SBOM; the published digest is checked again.
Docker Hub copies directly to `latest`, so no public staging tags accumulate. GHCR retains only
already-inspected version-scoped staging images for its recovery protocol, and rechecks their
digests on resumed publication. Rejected candidates remain private and disappear with the runner.
A file deleted by a later image
layer still fails. Package assembly and asset collection enforce the same archive policy.

The policy rejects lab directories, test result/coverage files, Miningcore test assemblies,
wallet/keytab/credential-cache artifacts and Git metadata. Captured `docs/fixtures` proof
data stays in the source repository; binary packages ship the Markdown operator guides.
Application payloads additionally
reject build/cache/log directories, dumps, bundles, private configs and recovery journals.
Normal OS logs, operator documentation, example configs and migrations remain permitted.
The gate combines path policy with a checksum-pinned Gitleaks scan of allowed file contents,
including binary/UTF-16 strings, image configuration and digest-verified attestation payloads.
Pattern scanning cannot prove the absence of every possible secret or malware. Generated lab
data belongs in temporary directories or ignored `build/test-lab`, never in a publish directory.
The scanner reads tar headers and regular-file streams without extracting archive-controlled
paths or executing contents; image pulls/saves need Docker. Zstd
layers fail closed with an explicit diagnostic: export uncompressed or gzip layers for
inspection. The signature check follows [RFC 8878](https://www.rfc-editor.org/rfc/rfc8878.html).
Index copying uses Skopeo's [`--all --preserve-digests` contract](https://github.com/containers/skopeo/blob/main/docs/skopeo-copy.1.md).

To reproduce registry identity enforcement, run as the ordinary Linux lab user:

```bash
python3 -B scripts/test-lab/validate-registry-content-gate.py
```

This check requires Docker/Buildx, Skopeo and PyYAML (`sudo apt-get install skopeo python3-yaml`).
It runs automatically in a mandatory Release job and before manual Docker Hub publication;
it can also be run locally. Two digest-pinned registries on ephemeral loopback ports model
the private candidate store and the public destination. The test builds non-executable clean
and contaminated fixtures and executes both workflows' actual publication commands. It verifies
that a rejected candidate's manifest and contaminated layer are absent from the destination,
that `latest` retains the clean digest, and that clean publication preserves the image index,
provenance and SBOM. The test removes its registries, builder and local fixture images on exit.
It never publishes to Docker Hub or GHCR. Registry, BuildKit and SBOM-generator downloads require
network access; actual publication testing remains confined to the two disposable registries.

The documented local lab is WSL2 `Ubuntu` (Ubuntu 26.04.1), running as the ordinary
`ubuntu` user. Keep Linux source and build outputs separate from Windows outputs.
The December 2026 lab installation at `/opt/miningcore-test-lab/dotnet-10.0.405`
contains SDK **10.0.405**, Microsoft.NETCore.App **10.0.16** and Microsoft.AspNetCore.App
**10.0.16**. Fresh `ubuntu` login shells select it automatically.

In an existing shell or at the start of a non-login script, source the lab environment
before invoking `dotnet` or a test helper. It sets `DOTNET_ROOT`, `DOTNET_ROOT_X64` and
`MININGCORE_PRIVATE_DOTNET_ROOT` and puts the private SDK first on `PATH`.

```sh
. /opt/miningcore-test-lab/dotnet-env.sh
command -v dotnet       # /opt/miningcore-test-lab/dotnet-10.0.405/dotnet
dotnet --version        # 10.0.405
dotnet --list-runtimes  # Both 10.0.16 frameworks under the private SDK
```

If the checkout reports that a compatible SDK was not found, check the selected path.
The original SDK 10.0.114 and the November SDK 10.0.115 are below the `global.json`
minimum of 10.0.116. See the [private SDK servicing procedure](../../docs/dependency-security.md#deployment-when-distribution-packages-lag).

The payout recovery helper checks the real CLI's runtime policy before creating temporary resources and
uses the selected host for its systemd units too. The lab has native build prerequisites (including
Rust/Cargo), and Bitcoin Core 31.1, Litecoin Core 0.21.5.8 and Dogecoin Core 1.14.9
at `/opt/miningcore-test-lab/bin/{bitcoind,litecoind,dogecoind}`. PostgreSQL server
binaries must be installed under `/usr/lib/postgresql/*/bin` (or selected with
`MININGCORE_TEST_POSTGRES_BIN`).

## Restricted operator schema privileges

From the repository root, as the ordinary lab user:

```sh
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-operator-schema-privileges.py
bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-merged-route-restore.py
```

The full disposable lab and PostgreSQL 15–18 CI lanes pass the restored database to
`MergedEntitlement_UsesRecordedPolicy`, which settles the restored PROP round
twice through the payout manager and verifies exactly one 25/75 allocation.
The standalone Python command checks SQL, not live settlement. It verifies
v1 and populated v2 upgrade rollback and preservation of captured terms and
historical approvals, using the documented runtime grants for admission.
It also verifies that a confirmed RC.3 Zano block passes ordinary inventory
but stays unstamped after migration. Run `ZanoSolo_HoldsLegacyLiabilitiesAndPaysOnlyBoundFinderOnce`
to verify the corresponding startup refusal. The SQL drill runs
the relay resolver via `psql -X -1` against fresh and upgraded RC.3 databases
on each major. Use a checkout containing the RC.3 commit (`8dc11d24a`).
The drill checks the ordinary-only, merged SOLO, winning-share and combined
layouts, repeat approvals, contradictory evidence and UTC parsing under two
session settings. Expected refusal cases must leave the ledger unchanged.
The RC.3 direct case removes a shared candidate index and checks that only
the idempotency migration repairs it, not outbox installation. Run the
`FullyQualifiedName~CustodialPolicy_Upgrade_` filter under `with-postgres.sh`
for implicit and explicit BTC, opt-in and custodial BCH, standalone and
recorder-only merged ledger approval, and payout-only route matching.
The restored route must admit and complete a synthetic batch for each side
with no outstanding batches. No wallet RPC is made.
To reproduce the PostgreSQL CI evidence check, run the entire
`FullyQualifiedName~CustodialPolicy_` filter with a TRX logger and run
`python3 scripts/release/test-custodial-evidence.py --self-test <path-to-trx>`.
Use the complete, flat VSTest report, including its summary, counters,
test definitions and execution IDs. Every required class, method and case
must pass exactly once; extra passing cases are allowed. A filtered extract
of result rows alone is not evidence.

For the historical drain control only, include
[LegacyWindowTests.cs](fixtures/LegacyWindowTests.cs) in a disposable copy of
the RC.3 test project at `8dc11d24a`. In that disposable tree only, use the RC.4
YamlDotNet dependency instead of the obsolete transitive version. Keep the RC.3
payment sources unchanged. Run without starting services:

```console
dotnet add src/Miningcore/Miningcore.csproj package YamlDotNet --version 18.1.2 --no-restore
dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj -p:MiningcoreStratumListenerSmoke=true \
  -p:UseAppHost=false -p:DisableGitVersionTask=true --filter FullyQualifiedName~LegacyWindowTests
```

Expect seven passes. The finder has no shares in the window; a different worker
fills it. Check the individual credits and the 50-unit total. Zero means **no**
finder entry. Compare with `WindowSettings_AgreeAtStartupInApiAndInBookedBalances`
on RC.4 (sum its two workers' credits):

| PPLNSBF settings | RC.3 finder / workers | RC.4 finder / workers |
|---|---|---|
| No settings object | 2.50 / 47.50 | 2.50 / 47.50 |
| `factor: 2` only | 0 / 50 | 2.50 / 47.50 |
| `factor: 2` and `blockFinderPercentage: 0` | 0 / 50 | 0 / 50 |

On RC.3, PPLNS without a settings object credits the worker all 50 units. Empty
settings under either scheme and bonus-only PPLNSBF settings must fail with a
zero divisor before any credit. Never deploy this test build or apply RC.4
defaults to unpaid work.

The PostgreSQL 15–18 compatibility jobs also run the operator provisioning fixture with each major's
own server and client. To reproduce one lane with Docker, run
`bash scripts/test-lab/test-operator-schema-matrix.sh 15` (or 16, 17, 18).
It uses pinned official PostgreSQL image digests and the host's Python 3; the test
container has no external network, port mapping or apt installation. Refresh the
fixture digests when qualifying new maintenance releases. The regular PPS service
jobs continue to track their respective major tags separately.

The fixture restores a legacy schema ACL into a fresh cluster and runs the documented
provisioning batches and actual SCRAM logins. It exercises rollback, inherited and
assumable roles, administrator-approved remediation, and the real recovery-audit and
wallet-control functions. It needs no wallet or production credentials. See the
[operator runbook](../../docs/operator-schema-privileges.md).

## Run the suite

### Admission and relay review verification — 18 November 2026

The follow-up availability fix at `ff1b48906dcc80de99864c12b8212925a64b5b2d`
was rebuilt non-incrementally (application and native libraries), with zero warnings/errors.
All **212 focused admission/recorder/relay/Bitcoin fail-stop tests passed, no skips**,
including unexpected subscriber exceptions through both publication entry points: failed
process status, cancellation, one host shutdown request and rejection of previously admitted
responses. The transition happens after releasing the admission read lock.

`measure-pps-capacity.sh` then ran alone against that rebuilt revision in a disposable
PostgreSQL cluster. Both tests passed: 60,000 shares at 1,000/s for 60 seconds, followed by a
10,000-share burst per topology, with exact liabilities, zero overflow/fallback/fail-stop and
empty queues after drain. These figures supersede the earlier measurements below:

| Topology | Sustained ack p95 / p99 | Burst offering / drain after offering | Burst ack p99 |
| --- | --- | --- | --- |
| Local | 20.615 / 22.203 ms | 0.039 / 1.263 s | 1263.486 ms |
| Relay | 25.529 / 37.176 ms | 0.108 / 1.608 s | 1608.657 ms |

Raw CPU/device-I/O/PostgreSQL-process samples and TRX are retained privately under
`build/test-lab/pps-capacity-TNgW8cJF`; capacity TRX SHA-256:
`fff7b4eefececfe18748d0277b1508fec525405e72f2334318ef0f0c1f67806b`.
Focused TRX SHA-256: `5d3980b3deb1be8d5a7ef4d701a8493b6750db9daed6f72fb9edcfc9ac2d5aa0`.
These are lab measurements, not production latency guarantees. Seven reconciliation utility
tests also passed, including 10,000 recipients / 20,000 payment records, historical-batch
rejection and non-sensitive CLI diagnostics. Current-head CI is recorded in PR #292.

Production revision `443871bc0` and corrected test revision
`6f9e11e9d2c398d6c363321611f30a60601b66a3` were verified in the documented Ubuntu lab.
The non-incremental native/application build passed; the test-attribute import was then
corrected and tests rebuilt against those unchanged application/native outputs. Both build
warning audits passed. The focused recorder, admission, relay, payout and capacity suite passed
**227 tests, no failures/skips**. The complete wallet/control/TLS/Kerberos matrix then passed
**248 tests, no failures/skips**, in 21m06s. Private matrix TRX SHA-256:
`ca1a74111f0fc22899307154f3c6ff3f69930d041cf5207b15039ef8f77b1a47`.

The live-maturity companion test matured 128 Bitcoin blocks while the payout process continued
cycling. Four distinct recorded payment batches matched wallet transactions, with no pending
blocks, duplicate receipts or lost rewards. The assertion permits any legitimate count >= 2.

The native relay fixture used 256-byte user-agent payloads, 10,000 offered shares, native
send/receive HWM 128, and an explicitly stalled receiver. PPLNS persisted 4,965 unique rows
(5,035 missing); PROP persisted 4,901 (5,099 missing), despite successful native sends and zero
managed queue rejections. A persisted FIFO tail marker preceded shutdown. All 32 shares sent
without a subscriber were absent in each scheme. These measurements demonstrate a loss
boundary under this controlled workload; OS buffers/timing change the threshold and HWM 128
does not mean that the 129th share is necessarily dropped. See the relay guide's deployment
risk acceptance and discrepancy alerts. No durable remote acknowledgement is claimed.

With 64 simultaneous near-1 MiB submissions and a blocked publisher, 16 were admitted and 48
refused; queued payloads stayed at 16,761,088 bytes. Managed allocation delta was 53,569,512
bytes; GC deltas were 1/1/1. The shared test process's lifetime peak RSS was 522,629,120 bytes,
including other tests: this is not an isolated relay-memory ceiling. Concurrent publication now
waits for its subscriber, latches subscriber failure and prevents later callers silently skipping
an observer that Rx detached after an exception.

Both PPS topologies again sustained 1,000 shares/s for 60 seconds and recovered 10,000-share
bursts with exact durable liabilities and no overflow/fallback/fail-stop. Local/relay sustained
acknowledgement p99 was 22.763/29.630 ms; burst drain after offering was 1.220/1.092 seconds.
Current release-tool tests, real-registry qualification and exact-head CI are recorded in PR #292
separately; the figures above do not imply production publication or Docker Hub qualification.

### Explicit GHCR qualification

The Release workflow's manual `qualify_ghcr` input defaults to false. On an authorized
branch run, enabling it publishes only a non-executable synthetic fixture to
`ghcr.io/<repository-owner>/miningcore-release-qualification:qualification-<sha>-<run>-<attempt>`.
It uses the repository's Actions identity with only `contents:read` and `packages:write`,
the same registry identity/permission model as production publication. No Docker Hub account
is needed. It does not alter package visibility or production aliases.

The helper checks the private image and all attestations before any remote write. It starts
a real chunked upload of a fresh 8 MiB synthetic layer, stops after the registry confirms a
partial byte range, and checks that the unfinished blob is not visible. It then exercises the
normal publisher, injects a lost response after the registry copy completes, retries the same immutable source/tag, then independently downloads
all OCI data with Skopeo and verifies the index and provenance/SBOM payload hashes. The
`ghcr-qualification-evidence` artifact records those identities and the exact workflow source.
Keep it with the operator's package-access/permission review before enabling production.
The recovered partial layer's downloaded digest is checked too. The unfinished upload session
is cancelled on exit; the report records whether cancellation succeeded (OCI permits server
expiry if cancellation fails). Production flags remain disabled until the required
qualification and its permission/cleanup evidence are reviewed. Qualification tags are
retained as evidence; delete only the identified disposable package versions after review,
using a separately authorized operator identity. The workflow has no package-delete grant.

### Persistent Windows native toolchain

The Windows lab also has Visual Studio 2022 with the persistent MSVC v143 x64/x86
component (`Microsoft.VisualStudio.Component.VC.Tools.x86.x64`) and Windows 11 SDK
26100 installed. The 11 November 2026 installation provides MSVC 14.44.35207.
The Odocrypt build helper discovers it through `vswhere`; no per-session toolset
override or `BuildOdoCryptWindows=false` is needed. Preserve these components when
servicing Visual Studio. Use the normal Windows build to verify native compilation,
then the repository's Odocrypt tests to verify loading and hash vectors.

### Ubuntu managed and live fixtures

Validate an exact committed revision in a separate Linux checkout. From the source
checkout in PowerShell, export a bundle (including Git history for GitVersion):

```powershell
git bundle create build/test-lab/miningcore.bundle --all
wsl -d Ubuntu --exec git clone /mnt/c/path/to/miningcore/build/test-lab/miningcore.bundle /home/ubuntu/miningcore-review
wsl -d Ubuntu --exec git -C /home/ubuntu/miningcore-review checkout --detach <commit-sha>
wsl -d Ubuntu --exec bash -c '. /opt/miningcore-test-lab/dotnet-env.sh && exec bash /home/ubuntu/miningcore-review/scripts/test-lab/run-tests.sh'
```

Create `build/test-lab` first if needed. Substitute the actual source path, a new
Linux destination, and the reviewed commit SHA. The checkout must contain only
that revision; do not overlay unrelated working edits. The runner locates its own
repository root. Keep Windows and Linux build outputs separate.

The runner restores serially with the repository's NuGet audit policy, forces a non-incremental
managed/native build, audits warnings and runs the complete .NET suite with real
coin-daemon and PostgreSQL fixtures enabled. PostgreSQL TLS fixtures cannot run as
root. Results are in `build/test-lab/build.log` and `build/test-lab/ubuntu-test-lab.trx`.
Pass ordinary `dotnet test` options after the script path when focused checks are needed.

For a full native run, check the TRX with
`python3 scripts/release/test-native-family-evidence.py build/test-lab/ubuntu-test-lab.trx`.
This requires all six template-binding cases (#319): Alephium, CryptoNote, Conceal,
both Zano V1 login methods and Zano V2. They exercise TCP responses with controlled
template changes, not live upstream networks. Also require the submission cases:
CryptoNote/Conceal generate native proofs, Alephium injects a deterministic hash,
and Zano uses controlled ProgPoW outputs, real native rejection of malformed
templates and loopback candidate RPC. No funds or external wallets are involved.
A filtered run is not full evidence.

The runner also invokes `test-recovery-socket-copy.py`: two private
PostgreSQL instances at the same port exercise interrupted journal recovery with a
physical database copy, an alias redirected with a live connector, a pooled reopen and a
legacy v3 parent-directory endpoint. Only the original ledger may complete the import.
The native lab additionally tests a pending v7 TCP import with a physical copy
taking over the identical SCRAM-protected loopback listener. The fixture checks
hosted recorder shutdown, Beam intake resumption, and threshold updates through
wallet selection against the active ledger.
Compatibility CI also runs this fixture on PostgreSQL 15–18 using the job's service image
in a separate network-disabled container; no additional database installation is needed.
The same-listener **TCP recovery** takeover runs in the native Linux lab, not in those
network-disabled containers. The payout-routing relay uses SCRAM and connects to private
PostgreSQL loopback listeners (via docker exec in the network-disabled lanes). A separate
TCP-to-Unix relay must refuse local payout ownership: PostgreSQL cannot attest a TCP
endpoint on that connection. The fixture administrator uses a separate private credential.
The restart drill also rebinds a mixed journal containing work from two server starts
and verifies that only the original database receives one manifest and the expected shares.
Restart coverage includes a multi-batch manifest-absent journal and rejection of
source-only restores after archive durability. The wallet-control integration
suite separately exercises same-database schema changes during settlement,
PPS accounting, Pearl holds/intents and API threshold updates.

For changes to the fresh installer or Beam decision migration, also run
`bash scripts/test-lab/with-postgres.sh python3 scripts/test-lab/test-beam-install.py`
from the same checkout. This uses psql and a separate disposable cluster to
verify fresh-install rollback and retry, refusal of an incomplete decision
archive, exact receipt binding across same-height claims, preservation of
ordinary share credit, and idempotent migration of reviewed historical cases.

By default, `with-postgres.sh` creates a disposable PostgreSQL cluster on a random
loopback port and removes it after the command finishes. Its randomly authenticated test-only `miningcore`
administrator is required by role-management and accounting-migration fixtures;
the shared lab database remains unchanged. To use an existing **disposable test**
database instead, set `MININGCORE_TEST_POSTGRES` to an administrator connection.
Never use a production database. For a test-only rerun of an unchanged build, the
wrapper can execute `dotnet test ... --no-build --no-restore` with the same daemon
environment variables exported by `run-tests.sh`.

The forced rebuild prevents `PreserveNewest` from retaining stale `coins.json`, schema
or example configuration after syncing older source timestamps. Do not remove it when
reusing a persistent lab. NuGet auditing must remain enabled.

## Wallet-control session security and protocol upgrade

With the ordinary lab environment exported, run the security, ownership and transport
regressions against disposable PostgreSQL using the freshly built revision:

```bash
bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
  --no-build --no-restore \
  --filter 'FullyQualifiedName~WalletPayoutControlIntegrationTests|FullyQualifiedName~PostgresConnectionPolicyTests|FullyQualifiedName~PostgresTlsIntegrationTests|FullyQualifiedName~PayoutManagerLeaseIntegrationTests|FullyQualifiedName~PayoutOwnershipRecoveryIntegrationTests' \
  --logger 'trx;LogFileName=wallet-session-security.trx' --results-directory build/test-lab
```

`CompletionRequiresOriginalBackend_EvenWithReadableIdentityAndReacquiredLock` opens
distinct runtime sessions, copies readable identities, transfers the advisory lock,
disconnects the original and tests a simulated reused PID with a different backend
start time. Each unauthorized completion must fail; only an audited operator
reconciliation may resolve the batch. Same-session completion retries must work.

`DisposedGuardClosesBackendInsteadOfReturningCompletionAuthorityToPool` enables
pooling for ordinary connections and verifies that disposing an unresolved payout
guard actually closes its backend. A later connection cannot inherit its authority.

`ProtocolOneUpgrade_PreservesOutstandingHistoryAndRequiresOperatorReconciliation`
reproduces the original replacement-session exploit using the archived **test-only**
protocol-1 fixture, then tests the real atomic migration. Active owners, unpaused state,
runtime callers and repeat upgrades must fail without altering history. New startup
rejects protocol 1; protocol 2 preserves legacy batches and requires reconciliation.
The unconditional parity test checks fresh-install and upgrade function definitions.

The three non-superuser owner-visibility regressions require only
`MININGCORE_TEST_POSTGRES`, independently of the Bitcoin daemon opt-in. They exercise
fresh installation and protocol-1 upgrade, inherited versus non-inherited statistics
privileges, revocation/restoration and both actual function owners during startup.
The PostgreSQL 15–18 CI matrix runs these same tests and requires all three to execute
and pass without skips, covering the role-inheritance differences between majors.
To rerun them in a disposable lab cluster after the audited build:

```bash
bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
  --no-build --no-restore \
  --filter 'FullyQualifiedName~NonSuperuserControlOwner_|FullyQualifiedName~PreflightChecksBothActualFunctionOwnersForStatisticsVisibility'
```

The connection-policy tests check GSS preference for omitted/optional TLS and GSS
disablement for mandatory TLS. The live TLS matrix checks encryption and rejects
missing TLS, wrong trust and hostname mismatch where required. For live Kerberos
negotiation, run the separate realm-backed matrix below. To include the wallet cases,
run this filter through `with-wallets.py` and
export the pinned Pearl worker as below. Keep manifests and wallet logs private.

## Live Kerberos/GSS and TLS matrix

The Ubuntu lab can run a real MIT KDC and PostgreSQL with fresh principals, keytabs
and credential caches. No production realm, credentials, DNS configuration, system
keytab or system service is used. Install the missing tools as the ordinary lab user
into a **fresh** private directory (reuse that verified installation for later runs):

```bash
kerberos_root="$HOME/miningcore-test-lab/kerberos"
bash scripts/test-lab/install-kerberos-tools.sh "$kerberos_root"
```

The installer downloads pinned versions from the lab's authenticated Ubuntu repositories,
verifies the committed [SHA-256 manifest](kerberos-packages.sha256) **before extraction**,
extracts them without executing maintainer scripts, and retains package provenance.
Unavailable versions or changed artifacts fail the installation; there is no fallback
to the repository's latest version. Review version/hash updates together and rerun
the full live matrix before qualifying new artifacts. The pins cover the extracted
tools, not the host OS/runtime libraries; record those versions with every result.
It does not install or start a system KDC. Package
names target Ubuntu 26.04 amd64; update repository metadata through normal lab
maintenance before installing tools. The host needs the ordinary MIT GSS/Kerberos
runtime libraries and the existing PostgreSQL/native-build prerequisites.

After an audited build of the committed revision with the verified private SDK:

```bash
export MININGCORE_TEST_POSTGRES_BIN=/usr/lib/postgresql/18/bin
python3 scripts/test-lab/with-kerberos.py --tools "$kerberos_root/tools" -- \
  dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj --no-build --no-restore \
  --filter 'FullyQualifiedName~PostgresGssIntegrationTests|FullyQualifiedName~PostgresTlsIntegrationTests|FullyQualifiedName~PostgresConnectionPolicyTests' \
  --logger 'trx;LogFileName=kerberos-gss.trx' --results-directory build/test-lab
```

The wrapper binds the KDC to a random loopback port and creates only a private
`MININGCORE.TEST` realm. PostgreSQL binds loopback too and requires GSS authentication
with an exact realm-qualified principal mapping. Each connection is checked using
`pg_stat_gssapi` and `pg_stat_ssl` for its own backend, then transfers a 100 KB payload.
This distinguishes authentication from actual transport encryption.

The matrix covers omitted and all six explicit TLS modes, legacy TLS flags, ordinary
and dedicated guard connections, trusted TLS with GSS authentication, and rejection
of missing/unmapped client credentials or an incorrect server keytab. With working
GSS encryption first established on the same endpoint, mandatory TLS must reject
disabled TLS, an untrusted/expired certificate or hostname mismatch. A negative
control reproduces the old forced-GSS-disable plaintext regression. Deliberate
loopback-trust cases verify that optional modes can fall back to TLS or plaintext
when no GSS credentials exist; optional preference is not an encryption requirement.

Credential-negative cases select their native cache before starting a fresh client
process; changing managed environment variables after GSS initialization does not
reliably replace acquired credentials. Tests run in the serialized PostgreSQL policy
collection. The private realm disables short-name domain qualification as well as
DNS canonicalization, keeping its synthetic localhost principal independent of the
host's resolver search suffix. The wrapper stops its own process groups and removes temporary
realm keys/caches on exit. Keep test diagnostics private; never publish keytabs,
credential caches or Kerberos traces. Without the opt-in environment, the seven
methods are explicitly skipped; a successful ordinary CI run is not live GSS evidence.
This qualifies MIT Kerberos on Linux, not Windows SSPI, Active Directory or cross-realm trust.

## Wallet compatibility matrix

The additional wallet fixtures use disposable private chains and production payout
handlers, the real wallet RPCs, a real PostgreSQL control lease, and an HTTP proxy
that can discard an accepted spending response or hold it until client cancellation.
No production wallet, password or public-chain funding is needed.

Install the pinned tools as the ordinary lab user in a private directory. The
installer verifies SHA-256 before extraction and does not run package maintainer
scripts or install wallets on the system PATH. Python 3.12+ is required for safe
archive extraction. Zano needs a separate upstream **testnet** build: its mainnet
release refuses fresh-chain spending below its built-in checkpoints.

```bash
sudo apt-get install -y g++-12 cmake git curl python3 libssl-dev libzstd-dev libjitterentropy3-dev
wallet_root="$HOME/miningcore-test-lab/wallet-compatibility"
python3 scripts/test-lab/install-wallet-compatibility.py "$wallet_root"
bash scripts/test-lab/build-zano-testnet.sh "$wallet_root"
python3 scripts/test-lab/with-wallets.py --root "$wallet_root" -- \
  bash scripts/test-lab/with-postgres.sh dotnet test \
  src/Miningcore.Tests/Miningcore.Tests.csproj --no-build --no-restore \
  --filter 'FullyQualifiedName~LiveWalletCompatibility' \
  --logger 'trx;LogFileName=live-wallets.trx' --results-directory build/test-lab
```

For [Zano SOLO qualification](../../docs/zano-solo.md), use the same verified
testnet build and a fresh disposable chain. This separate mode does not
enable or replace the wallet compatibility matrix:

```bash
python3 scripts/test-lab/with-wallets.py --root "$wallet_root" --zano-mining-only -- \
  dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj --no-build --no-restore \
  --filter 'FullyQualifiedName~ZanoTestnetMiner' \
  --logger 'trx;LogFileName=zano-mining.trx' --results-directory build/test-lab
```

Require one pass and no skip. The fixture binds loopback only, funds private
wallets and supplies a private manifest. The test uses a CPU miner with the
native ProgPoWZ library and a difficulty-one daemon, not a third-party GPU
miner. It checks V1/V2 TCP submissions, duplicate rejection and separate
manager lifetimes. Do not supply an external wallet or mainnet endpoint.

For wallet qualification, also run the wallet compatibility matrix above.
Require both Zano cases. The fixture saves and restarts the funded wallet.
Before spending, route identity reads to a second, distinct reopened wallet
through the same proxy. Require configuration refusal and unchanged balances,
then restore the original wallet, reconfigure and require a positive wallet
file size on the post-payment save. Record a pending finder using the actual
block mined 12 heights below the fixture tip. Cap the proxy's reported
unlocked funds at the page plus fee, verify a deferral after the daemon header
read, then restore unmodified balance replies. The candidate must remain
protected during the real transfers. Send to 31 standard recipients using multiple
mined inputs and room for change, then drop a subsequent transfer reply.
On this pre-HF4 chain the standard case deliberately uses 30 × 0.1 plus
0.09 and a 0.01 fee, leaving one 0.9 change output from four coinbases.
Other amounts can produce multiple change outputs here, unlike the modern
wallet path. This is not a general pre-HF4 payout qualification.
Separately pay a classic eight-byte integrated recipient, then cancel while
waiting for the next reply. Each successful transfer must persist every
recipient once; each ambiguous transfer must retain its batch for
reconciliation. Never fund the deterministic test keys outside this
disposable private network. The CPU miner test alone does not test transfers.

The short chain does not activate the modern forks. Also run the required
[native PoW vectors](../release/fixtures/native-cpu-vectors.md#zano-pow-coinbases)
against the exact library being deployed. These complement, not replace,
live modern-fork qualification under #334.

### Zano fork rehearsal

Only use the pinned, offline TESTNET fixture with disposable lab keys.
The default tip is 30. To test activation, run from the repository root
with the wallet root, SDK, native libraries and PostgreSQL configured as
above. Do not mount production wallets or a production database.

```bash
set -e
for tip in 850 1050; do
  MININGCORE_ZANO_LAB_HEIGHT="$tip" python3 scripts/test-lab/with-wallets.py \
    --root "$wallet_root" --zano-mining-only -- \
    dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj --no-build \
    --filter FullyQualifiedName~ZanoTestnetMiner
done
MININGCORE_ZANO_LAB_HEIGHT=1080 python3 scripts/test-lab/with-wallets.py \
  --root "$wallet_root" --zano-mining-only -- bash -c '
    export MININGCORE_TEST_WALLET_MANIFEST="$MININGCORE_ZANO_LAB"
    bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
      --no-build --filter "FullyQualifiedName~ZanoTestnetMiner|(FullyQualifiedName~LiveWalletCompatibility&DisplayName~zano)"'
MININGCORE_ZANO_LAB_HEIGHT=1080 MININGCORE_ZANO_LAB_OVERSIZE=1 \
  python3 scripts/test-lab/with-wallets.py --root "$wallet_root" --zano-mining-only -- true
```

Require one miner pass per activation run (heights 851/852 and 1051/1052),
then one miner and both wallet cases on HF6, with no skips. The last,
independent negative control sends one 33-destination request to a throwaway
wallet and requires generic `-4`. Check the private run's `zano.log` and
`zano/wallet-internal.log` for the output-limit failure. It does not expose
that wallet to subsequent tests. Never infer that a real `-4` means no
broadcast. The pinned testnet activates HF7 at 500001; these runs do not
reach it. Record modern-chain, independent miner, wallet restart, fee
reserve, nonce-memory and database-growth evidence under #334 before
production. Do not expire proof ownership or prune financial history to
meet soak targets.

#### Extended Zano HF7 qualification

Use the **non-root, isolated Ubuntu lab** and the prerequisites in the
[NVIDIA instructions](#zano-nvidia-gpu-rehearsal) below. Stage the verified
Rigel binary first. Use a clean, dedicated checkout with its matching native
libraries, Debug test build and offline TESTNET source/build. No production
endpoints, credentials, wallets or ledgers. Keep the 20 GiB minimum free
space **in addition to** space for the prefix, one full LMDB copy per window
and one for the wallet tests. Private runs are retained, not pruned.

```bash
set -euo pipefail
umask 077
python3 -B scripts/test-lab/test-zano-qualification.py
python3 -B scripts/test-lab/verify-zano-gpu.py --self-test
# Rehearse the same assertions cheaply; this does NOT qualify HF7.
python3 -B scripts/test-lab/qualify-zano.py --root "$wallet_root" --fork 6
# Build or resume the private prefix, then run one GPU window and the wallet suite.
python3 -B scripts/test-lab/qualify-zano.py --root "$wallet_root" --fork 7 --prepare-hours 96
```

The 1–96 hour limit applies only to prefix generation. It is fixed at launch;
the GPU and wallet checks start as soon as the prefix is ready and retain
their own limits. No consensus or activation changes:
the offline daemon validates each difficulty-one block. Only the private
bootstrap uses synthetic historical timestamps. No external peers are needed.
The prefix builder and both disposable HF7 fixtures set
`--db-cache-l2 510000` to keep the all-PoW
history scan from exceeding the default cache. This is an entry limit per
container, not a memory cap. The builder checks Linux `MemAvailable` at
startup and every 100 blocks and pauses below 2 GiB. Restore headroom
before resuming. Each HF7 copy requires at least 8 GiB available before
daemon launch for the cold history scan, wallets and test host; it rechecks
the 2 GiB floor after each funding block. Earlier forks retain daemon defaults.
To pause prefix generation, create `$wallet_root/zano-hf7-seed/STOP`.
After shutdown, inspect private logs and remove that marker when ready.
Resume with the same command after a pause or time limit. Do not start a
second builder, edit the database or create a completion marker by hand.
The builder rechecks the pinned binaries, genesis and live canonical height.
At 500001 it shuts down before releasing the seed. Subsequent runs can omit
`--prepare-hours`; they refuse an unfinished seed. Each fixture copies only
the cold database under lock, verifies the same canonical hash and HF7
flags with zero peers, then mines 80 blocks for new disposable keys.
The wallet must report the daemon tip and funding before and after restart.

Use `--windows N` (1–10) to repeat the two-finder GPU test with a fresh
chain copy, keys and database each time. The extended run checks eight
reservations and submits a different block at the last winning height
after both miners shut down cleanly. This keeps the daemon's alternative-chain
scan out of the live work loop while checking the competing proof at depth zero.
HF7 allows six minutes for the GPU test including maturity, without changing
the 90-second limit per miner, ten-minute wallet setup or production RPC limits.
After another 60 blocks, all eight canonical winners must classify as
confirmed and the alternative as orphaned with zero reward. Independently
check each GPU TRX with `verify-zano-gpu.py --extended-fork 7 FILE` via
Python. HF6 ends at 1148; HF7 ends at 500149. A separate chain runs both
CPU protocols and the standard/integrated wallet cases. Each lost or
cancelled reply requires two distinct sends visible once each in wallet
history, no speculative second debit, one unresolved batch and refused
replacement writer ownership. **Never retry an ambiguous transfer.**

Require a new `summary.json` in the printed evidence directory. Check
the SHA, build provenance and TRX digests independently. Retain raw files
privately; publish only redacted counts and identifiers of the build.
These are bounded samples, **not** continuous capture, a sustained soak,
or a single ledger trace through settlement. Restarting a lease does not
rehearse a database crash, operator resolution or the next payment.
Keep those gates and read-only mainnet compatibility separate under #334.

#### Zano NVIDIA GPU rehearsal

Run separately from CPU and wallet tests: each must start at its own
fresh tip. This is a bounded **offline TESTNET** V1 interoperability check,
not a mainnet miner launcher. Use the same non-root Ubuntu WSL2 lab and
pinned TESTNET build as above. It needs one free NVIDIA GPU (device 0,
tested on RTX 3080 Ti), WSL CUDA passthrough, GNU timeout,
bubblewrap with unprivileged user/network namespaces, and the test build
with native libraries. The sandbox uses **/usr/bin/python3** (3.11+ for
`hashlib.file_digest`), not a virtual environment. Its interpreter symlinks
and standard library must resolve inside the read-only /usr mount without
/etc/alternatives. Use a disposable lab host: the sandbox trusts its GPU
driver and /usr contents. Do not run with a production database or keys.

Use only an operator-approved copy of [Rigel 1.23.2 for Linux](https://github.com/rigelminer/rigel/releases/tag/1.23.2).
It is third-party software with a developer fee. External connections,
including fee endpoints, are unavailable. Behaviour during a fee window is
unqualified: treat a stopped or stalled session as a failed run, not a
reason to enable egress. The archive digest below comes from GitHub release
asset metadata; the bridge pins a second digest computed locally from
the extracted executable. Rigel is not bundled or
downloaded by this test. Stage the archive as `rigel-1.23.2-linux.tar.gz`
in an empty private directory at `build/test-lab/334`. From the repository
root, with `wallet_root` set as above:

```bash
(
set -euo pipefail
umask 077
(
  cd build/test-lab/334
  echo 'eae492ffb64aeb4ab4ba7e66631567984a31d5adb1ef547bda6601aee1793f0d  rigel-1.23.2-linux.tar.gz' | sha256sum -c -
  tar --no-same-owner --no-same-permissions -xzf rigel-1.23.2-linux.tar.gz rigel-1.23.2-linux/rigel
)
results=$(mktemp -d "$PWD/build/test-lab/334/results.XXXXXXXX")
MININGCORE_ZANO_LAB_HEIGHT=1080 MININGCORE_ZANO_GPU_LAB=1 \
  python3 scripts/test-lab/with-wallets.py --root "$wallet_root" --zano-mining-only -- \
  bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
    --no-build --no-restore --filter FullyQualifiedName~ZanoGpuMiner \
    --logger 'trx;LogFileName=gpu.trx' --results-directory "$results"
python3 scripts/test-lab/verify-zano-gpu.py --self-test "$results/gpu.trx"
sha256sum "$results/gpu.trx"
)
```

The bridge checks the mounted executable digest and requires private
loopback. Only Stratum messages cross the pipes to the test's TCP connection.
No wallet directories, PostgreSQL credentials, external pool connections,
host network or overclock options are provided. Stop if namespace creation
or the binary check fails; do not bypass isolation. Each session is bounded
to 90 seconds with GPU temperature limits. A skipped case, no match,
timeout, forced shutdown, miner disconnect, nonzero bridge exit or missing
evidence is **not** a pass. Evidence is emitted only after both sessions
shut down cleanly and the final ledger checks pass. The host allows ten
seconds for shutdown (the bridge allows three seconds each for termination
and forced cleanup). On failure inspect the bounded bridge stderr tail in
the private test result; do not publish raw diagnostic logs.

Require one passed `ZanoGpuMiner_RecordsCanonicalProofsOncePerFinder`
and two result lines, one for each disposable wallet (standard and integrated).
Each session checks publication of same-header static targets 33554432 →
67108864 → 33554432, four independently solved blocks and four deliberate
replays. The pushes are consecutive: no proof is required during the
raised target. This checks continued interoperability, not adoption of the
raised target. At network difficulty one every valid hash is a candidate:
the non-candidate stale-difficulty path and receipt-time credit are not
exercised. Use `ZanoReceiptPinsCreditAcrossRetargetsAndEviction` and
`ZanoTcpRetargetActivatesOnlyAfterQueueAdmission` for deterministic credit
evidence and keep sustained real-miner retarget behaviour open under #334.
Every work poll and push, including each new height, must advertise the
expected header, seed, height and independently pinned target. The lab
checks the returned mix and compares each proof with the captured wire target,
not just the difficulty-one network. At shutdown all eight pending reservations
must still match the pool, height, finder, canonical hash, proof and original
reward policy. Require exactly one share per height with capped credit and
network difficulty 1. The fixture explicitly persists published shares through
`PersistSharesCoreAsync`; it does not exercise background recorder batching,
maturity or wallet transfers.

The counters cover **processed GPU submissions during the active collection
window** ending at the fourth accepted proof per finder. They exclude injected
replays and output drained during shutdown. A buffered repeat processed before
retirement counts as a live repeat; one processed afterwards counts only as
stale, even if already in transit. These are processing-order counts, not a
capture of everything transmitted. For a sustained #334 run use continuous
bounded capture with receipt ordering independent of database and RPC delays.
A GPU can find another nonce before the new tip reaches it. Only a previously
retired header may return `block expired`. These small, fast runs measure
neither production duplicate rates nor HF7, pooled rewards, V2 GPU
compatibility or payout readiness.

#### Pool-funded reserve qualification (#334)

Use the isolated wallet, PostgreSQL ledger and single payout writer above.
Keep the starter miner-funded. Use separate disposable pool IDs with fixed
pool-funded terms for this comparison. First require a passing
`ZanoSolo_UncreditedRewardsCannotFundFees` (not skipped). It checks that
even 100 unlocked ZANO cannot override missing or contradictory evidence
or quarantine, then permits the same payment with a valid pending proof.

For sustained runs vary pending candidates (0, 5, 30, 60), standard pages
(1, 10, 50) and integrated recipients. Each integrated recipient adds a
separate transfer. With no early deferral, expect two additional daemon
calls per pending candidate per transfer: canonical header and genesis.
Do not cache evidence between pages or disable the final identity checks.

- Record end-to-end payout cycle time, actual pages and integrated sends,
  pending count per page, and median/p95 header and genesis RPC latency.
  Separate classification and final admission calls from reserve checks.
- Time the ledger query separately using `EXPLAIN (ANALYZE, BUFFERS)`
  on the disposable database. Record row counts, query plan and duration.
- Compare fully funded runs with rapid wins and change locked after page
  one. Record unlocked versus total funds, payment delay in blocks, and
  the delta of `miningcore_zano_fee_reserve_deferrals_total` per pool over
  attempted pages. Use warnings to distinguish locked funds, shortfalls
  and missing evidence. Verify no deferred page was debited or sent and
  each eligible payment committed once after unlock.

Attach aggregate results to #334 without wallet identifiers or RPC payloads.
A synthetic timing run is not evidence of live HF7 or mainnet capacity.

### Wallet matrix environment

These package names are for the documented Ubuntu 26.04 lab. Build Miningcore first
with the verified SDK and export the ordinary lab daemon variables, including
`MININGCORE_TEST_BITCOIND`, as described above. To include the matrix in the full
suite, omit the filter. The wrapper sets `MININGCORE_TEST_WALLET_MANIFEST`, waits
for funding, runs the command, then stops only the process groups it created.
Without that opt-in, the wallet theory is explicitly skipped. Evidence, wallet
files and logs remain under a mode-0700 run directory; do not publish its manifest
or wallet logs, which may contain disposable wallet secrets.

| Family | Pinned wallet | Private-chain setup |
| --- | --- | --- |
| CryptoNote | Monero 0.18.5.4 | Regression chain, fixed difficulty, offline daemon; only the lab `fakechain` network label is normalized for the handler |
| Conceal | 6.7.6 | Testnet, loopback-exclusive peers, 40 normally validated difficulty-one blocks with target-spaced timestamps; default anonymity remains five |
| Zano | 2.2.3.608, source `09c052615e8327aca7d8c849f80d97f3342cc3d4` | Upstream `TESTNET=ON`, GCC 12 and checksum-pinned Boost 1.83; only gold-to-BFD linker selection changes; 30 validated private blocks |
| Equihash | Zcash 6.20.0 | Sapling regtest, no peers, legacy address RPCs explicitly enabled; blocks continue to mature asynchronous shielding/payments |
| Xelis | 1.25.0 (`b149b57a`) | Devnet's explicit PoW-skip funding mode, loopback-exclusive peers, authenticated wallet RPC |

Zcash is a legacy compatibility fixture; it does not establish compatibility with
Zebra/Zallet or recommend deploying the retired wallet. See the upstream
[zcashd retirement notice](https://github.com/zcash/zcash/blob/master/doc/book/src/user/end-of-life.md).
Sapling parameters are bundled by this version; no Sprout parameter download is
needed. These Debug lab tests retain the project's Debug peer-guard behavior for
isolated networks. They do not claim production network synchronization or live
TCP miner coverage.

Before deploying a different wallet version or fork, pin its exact version/source and
checksum in a disposable lab and repeat this matrix: paused admission, capability
probes, successful submission and accounting, response loss, cancellation, and
restart/reconciliation. For Equihash, also run the capability-transition and fragmented-fee
cases. Record the tested Miningcore commit, wallet identity and results; the existing
pinned results do not qualify an untested replacement. After the coordinated wallet
upgrade, restart Miningcore to adopt new capabilities immediately, preserving any
outstanding ownership/reconciliation requirements.

Each family verifies paused admission, a successful real payment and exact
accounting, then accepted submission followed by response loss and cancellation.
Uncertainty must preserve the unpaid liability and outstanding admission, retain
ownership, and refuse resume. Xelis additionally goes offline through its actual
wallet RPC, reactivates through Miningcore, and defers spending for that cycle.
The stale-height case deliberately injects lagging scan metadata into the real
wallet's response; the regular height read must subsequently permit payment.

### Fragmented Zcash conventional fees

The full wallet matrix also includes
`LiveZcashFragmentedFunds_MultiplePagesRejectConclusiveFeeShortfallThenRetry`.
It creates eight confirmed Sapling notes, pays an initial page, then deliberately leaves
a subsequent 50-recipient page enough for the preliminary reserve but insufficient for
the real wallet's input-dependent fee. A real conclusive rejection must retain liabilities
and complete admission. After funding, a later payout must settle the remaining recipients
without repeating earlier payments (101 distinct recipients across the scenario).
Run it with `with-wallets.py` and `with-postgres.sh`, using the same invocation as the
wallet matrix and filter `FullyQualifiedName~LiveZcashFragmentedFunds`.

## PPS capacity and relay saturation

For stable qualification, compare the release candidate with the deployed baseline
on the same lab hardware, database layout and offered share rate. Record accepted
shares/second, recorder queue depth and p95 time to durable acknowledgement, first
without a payout scan and then during one. Compare a mixed BTC/LTC/DOGE run
separately from Beam: its proof reservations have a different write cost. A
passing correctness suite is not a throughput or production-soak result.
For Beam, populate a disposable ledger to a representative number of historical allocated
windows and confirmed blocks, then repeat with a settlement backlog. Record the row counts,
the conflict query's `EXPLAIN (ANALYZE, BUFFERS)` plan and actual rows visited, and p95
end-to-end batch admission latency during a payout scan. Measure without a real wallet send;
an empty fixture does not establish a production latency bound.
To collect a synthetic reference point, set `MININGCORE_TEST_BEAM_ADMISSION_REPORT` to an
absolute, unused output filename and run `NonOwnerRuntime_PreflightAdmissionMetadataAndApiContract`
under the documented PostgreSQL fixture. It records actual query plans and the p95 of 40
warmed admissions for 25,000 allocated heights, first with no backlog, then with 5,000
pending blocks. It completes each test batch without invoking a wallet.

### Pearl precommitted PPS relay regression

After building the same source in the Linux checkout, export `MININGCORE_TEST_PEARL_WORKER`
as the absolute path to the checksum-verified worker from the documented
[Pearl build](../../docs/pearl-development.md). Then run:

```bash
bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
  --no-build --no-restore --filter 'FullyQualifiedName~PearlPpsAcceptanceKeepsCommittedIdentity' \
  --logger 'trx;LogFileName=pearl-pps-relay.trx' --results-directory build/test-lab
```

This opt-in case assigns the captured real SRBMiner proof to an isolated job, executes
the production native verifier and Pearl submission/candidate-store path, and acknowledges
only after accounting. It then recreates the publisher, receiver, recorder and candidate-store
objects twice, then launches two fresh OS processes that reload the durable candidate and
deliver duplicates over real CURVE sockets into the same PostgreSQL database.
It checks exact payload hashes, one receipt/share/credit, liability plus remainder conservation,
and no quarantine or fail-stop. It does not claim fresh GPU mining or an operating-system
reboot. Preserve the pinned worker provenance and the TRX with the tested revision.

### Capacity and failure boundaries

The requested capacity target is 1,000 shares/second for 60 seconds, followed by
a 10,000-share burst. `PpsCapacity_Sustains1000PerSecondAndRecovers10000ShareBurst`
and `PpsRelayCapacity_Sustains1000PerSecondAndRecovers10000ShareBurst` exercise
the production Stratum acknowledgement boundary and PostgreSQL recorder, including
real CURVE publication/receiver deduplication in the second case. They record
acknowledgement p95/p99/max, queue high-water marks, managed CPU, commit counts,
WAL bytes and PostgreSQL I/O timing. Every acknowledged share must have exactly
one statistical row and credit and the exact aggregate liability, with no overflow,
journal fallback or fail-stop. The offered-rate and recovery deadlines are asserted.

For process CPU and device latency, stop unrelated lab work first, install
`sysstat`, retain the SDK/daemon environment, and run:

```bash
bash scripts/test-lab/measure-pps-capacity.sh
```

The private results directory contains the commit, CPU/kernel/filesystem identity,
TRX, PostgreSQL `pidstat` samples and `iostat` device samples. Device measurements
describe the WSL virtual disk and may include other host activity; they are not a
production storage SLA. Repeat on the intended deployment hardware before sizing
it beyond the measured workload.

To measure the combined checkout and transaction-verification cost, run the local PPS capacity
case twice on an otherwise idle lab, with `MININGCORE_TEST_PPS_LOCAL_LEDGER=pooled`
and then `witnessed`. Both use connection pooling; only the second acquires the
live payout lease, verifies its ownership on recorder checkout and pins the PPS tables before writing. Retain the
sustained rate, p95 acknowledgement latency and queue high-water mark from both runs.

On 7 December 2026 both modes recorded 60,000 local PPS shares in 60 seconds,
then drained a 10,000-share burst. The same loopback PostgreSQL lab ran them sequentially:

| Recorder | Sustained ack p95 / p99 | Sustained queue peak (of 65,536) | Drain after burst submission |
| --- | ---: | ---: | ---: |
| Pooled, no payout owner | 4.96 / 6.41 ms | 103 | 0.835 s |
| Pooled, verified payout owner | 9.91 / 11.96 ms | 105 | 0.909 s |

Both queues returned to zero, with exact share counts and liabilities, no overflow,
and no recovery fallback. These are local measurements, not a latency guarantee
for a pool using a remote PostgreSQL primary.

`PpsRelayOverload_BoundsMemoryAndPreservesAcknowledgedLiabilities` independently
holds transport processing, saturates an eight-message test queue with no receiver,
and proves bounded rejection/fail-stop plus recovery without losing or duplicating
acknowledged PPS liabilities. `PpsHealthySlowDatabase_KeepsEveryResponsePendingUntilCommit`
holds a real database lock for 300 ms and checks that all 100 responses remain
pending until commit. The normal production recorder capacity remains 65,536;
small capacities in saturation fixtures intentionally reach failure boundaries.

## Optional TCP Stratum payout-pause staging smoke

Run this manually before adopting a release on an isolated LTC/DOGE staging deployment.
Use disposable regtest wallets/datadirs and a disposable database, unique pool IDs and
test beneficiary addresses. Never reuse production wallets, credentials or ownership rows.
Bind Stratum and daemon RPC to loopback or an isolated lab network. Use a real Stratum
client capable of submitting valid Scrypt work; an RPC call directly to a job manager
does not satisfy this smoke test. Record the release commit, client version, config hashes,
pool IDs and test interval in a private incident record, without wallet credentials.

1. **Before pause:** start the validated unpaused LTC/DOGE pair, connect the client through
   TCP Stratum and record successful subscription/authorization, job notifications and
   accepted shares. Mine regtest candidates and confirm parent/auxiliary records and
   beneficiary attribution in PostgreSQL. Capture wallet transaction IDs and accounting
   totals as the starting point. Keep payout schemes unchanged for the entire run.
2. **Enter pause:** stop every payout-capable process in the isolated deployment, let
   in-flight work finish and retain any durable ownership marker. Set only cluster
   `paymentProcessing.paused=true`, keeping enabled accounting switches and the same pool
   IDs. Follow the [pre-start and recovery procedure](../../docs/database.md#guided-payout-ownership-recovery)
   and verify each selected binary/configuration before restarting. Reconnect the client;
   pause is restart-only, so a reconnect is expected rather than uninterrupted TCP service.
3. **During pause:** submit accepted shares and mine parent/auxiliary candidates through
   the TCP client. Confirm durable share/candidate records and the expected scheme-specific
   accounting (including liabilities for a separately provisioned PPS/PROP run). Check the
   pause warning/gauge, preserve ownership and verify there are no new pool-originated wallet
   payout sends over at least two configured payout intervals. Regtest coinbase maturation
   and unrelated wallet transactions are not evidence of a payout; compare transaction IDs
   and recipients, not only wallet balances. Fail if shares are acknowledged without the
   required durable accounting or if any payout is sent while this process is paused.
4. **Resume:** stop the client and service, reconcile candidates and uncertain wallet outcomes,
   and use the explicit guarded ownership recovery only when the runbook permits it. Remove
   the temporary pause-only service override, clear the cluster pause and restart on the
   same history. Reconnect the TCP client and confirm accepted shares and new jobs again.
   Mature the staged backlog and observe at least two actual payout-manager cycles. Verify
   recorded wallet transaction IDs, balance/reward conservation and no duplicate allocation
   or sends for the same obligations.
5. **Evidence and cleanup:** retain redacted client protocol logs, timestamps, database
   counts/accounting totals, wallet transaction IDs and the pre-start receipts for all three
   phases. Mark the smoke failed or incomplete if any required observation is missing; merely
   connecting or receiving a job is insufficient. Stop the isolated processes and remove only
   their disposable resources after evidence capture.

This is an opt-in manual acceptance procedure, not a claim that TCP staging ran in CI.
The automated `PausedExample_RealStartupMiningPersistenceAndOwnershipRecovery` fixture
exercises production job managers directly. The additional #291 scenarios are covered by
the fixtures below; neither fixture group claims this optional TCP mining smoke ran.

## Combined pause, relay, backlog and PPS outage scenarios

Run `WalletPayoutControlIntegrationTests` through the runner above, or use its same daemon
environment and `with-postgres.sh` wrapper with a previously built, unchanged revision:

```bash
bash scripts/test-lab/with-postgres.sh dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
  --no-build --no-restore --filter 'FullyQualifiedName~WalletPayoutControlIntegrationTests' \
  --logger 'trx;LogFileName=wallet-topologies.trx' --results-directory build/test-lab
```

Allow at least 20 minutes for the focused group. Every database, role, wallet, daemon and
child service belongs to the fixture; the outage case starts and abruptly stops its own
loopback PostgreSQL server, never the shared lab server. Runtime roles remain distinct
from table owners and wallet-control operators. The private outage server uses the existing
TLS-policy fixture's loopback-only trust authentication; the outer lab wrapper uses SCRAM.

- `MixedLocalPauseProcesses_ShareWalletAndDatabaseWithoutSharingOwnership` starts separate
  locally paused and active service processes on one database/wallet. A third payout owner
  must fail. It distinguishes the local flag from the database stop, restarts the owner,
  and matches database payment receipts to actual wallet sends.
- `ExtendedPausedRelay_PersistsPpsAndMonitorsBoundedQueuesAndBacklog` runs for at least
  **620 real seconds**, crossing two production five-minute pause heartbeats. It feeds
  50 immutable PPS shares approximately every five seconds through real ZeroMQ and the
  production receiver/recorder, checks each durable credit and balance, keeps 64 blocks
  pending, and records queue high-water, overflow, storage growth and zero wallet sends.
  Synthetic validated evidence isolates relay/accounting behavior; it is not proof of TCP
  mining. Test-only repeats of the same IDs compensate for PUB/SUB loss and verify deduplication.
- `LargePausedBacklog_RestartsBetweenMaturityWavesWithoutDuplicateAllocationOrPayment`
  records 256 real regtest block/coinbase identities while locally paused, then uses three
  payout-process lifetimes and two maturity waves. It checks complete classification,
  reward/balance conservation, exactly two payment receipts and matching wallet transactions.
- `PausedPps_DatabaseInterruptionRequiresDurabilityBeforeAcknowledgementAndExplicitRecovery`
  holds a real database statement pending, abruptly stops PostgreSQL, and checks that PPS
  responses wait for authenticated journal durability. A fresh recorder imports and replays
  the evidence exactly once. A second outage plus injected journal-flush failure must produce
  no positive responses and must retain a fatal incident that still blocks startup after
  PostgreSQL returns. It invokes the production Stratum publish/acknowledgement boundary
  directly, without a TCP mining client.
- `PpsRelaySender_CommitsLocallyAndReceiverDeduplicates` verifies local PPS durability with
  the receiver absent, followed by real relay delivery and receipt deduplication in the same
  database. Mixed-scheme statistical traffic must not be duplicated by the sender's recorder.

The soak's bounded measurements describe that traffic and duration, not an indefinite pause
or capacity benchmark. Local pause suspends payout reconciliation/retention while PPS liabilities
continue growing. Monitor disk capacity, queue pressure, pending blocks, recovery evidence and
wallet reserves; stop admission before capacity is exhausted. Keep the shared database and
coordinated-version boundaries in the [wallet-stop guide](../../docs/emergency-wallet-stop.md).

## Live payout recovery and shutdown checks

For database emergency wallet admission, run the full suite and the focused
`FullyQualifiedName~WalletPayoutControlIntegrationTests` cases. They create disposable
databases and authenticated runtime/operator roles, start competing process hosts,
restart a private PostgreSQL server and exercise a real Bitcoin wallet. See the
[protocol, rollout policy and verified results](../../docs/emergency-wallet-stop.md).

After building the current source, run:

```powershell
wsl -d Ubuntu -u root --exec bash -c '. /opt/miningcore-test-lab/dotnet-env.sh && exec bash /home/ubuntu/miningcore/scripts/test-lab/test-payout-recovery.sh'
```

Substitute the separate checkout path when testing a PR. Root is used only to manage
temporary systemd units; PostgreSQL, the Python driver and the recovery CLI run as `ubuntu`.
The CLI uses a non-superuser role that owns its test database and `public`, matching the documented
installation. It must still be unable to drop the protected audit schema/table, rewrite rows, disable
triggers or insert rows directly. Every cluster/role gets a fresh random SCRAM
password kept in restricted files/environment; no trust authentication or fixed password is used. The script
creates an isolated PostgreSQL cluster and temporary units, tests the real CLI in
a pseudo-terminal, and checks redirected input, default keep, cancellation, exact
release, timestamp initialization, foreground startup, planned maintenance and simultaneous
application/database shutdown, idle timeout renewal, rejected flag combinations and protected audit permissions. It asserts the CLI effective UID and directly verifies that exit
78 does not restart while an ordinary failure does. It never
reboots the host or stops the shared lab database, and removes its temporary resources.

The service fixture uses the same `Wants`/`After` ordering as the packaged helper.
Ordering applies when both jobs are scheduled: independent database maintenance still
requires stopping Miningcore first, as the [ordering guide](../../docs/systemd-postgresql-ordering.md)
documents. Run the helper's regression checks with
`bash scripts/release/test-systemd-postgresql-ordering.sh` as well.
The .NET recovery integration tests cover active locks, changed owners/tables,
concurrent recovery, a terminated guard session, missing/denied schema, bounded large-table
history, cross-schema evidence, changed database/role/endpoint, audit rollback and uncertain commits.

The recovery live check also performs a logical dump/restore into another disposable database,
verifies that changed ownership OIDs refuse release before migration, reapplies the audit migration,
and confirms a guarded release preserves the original receipts. It also verifies the pool role
can still read old history but cannot append through retired endpoints, even with the payout lock. It covers both timestamp-detection
failures returning 78 from Main. The CI integration suite launches fresh process hosts for explicit
timestamp modes before Npgsql initialization and both detection failures; the terminal lab also
covers the normal-startup prompt path.

The live check also executes the [dedicated-login GRANT example and acceptance SQL](../../docs/database.md#dedicated-recovery-identity-and-permissions)
directly from the guide. It rejects missing permissions, PUBLIC/inherited application execution,
non-inherited recovery-role membership and migration-restored defaults, then proves with actual
database logins that application release is denied while restricted recovery records its own identity.
It also rejects audit DML/column-write grants, schema CREATE, administrative attributes, role
memberships and append-function ownership. A real terminal check verifies that a restricted login
keeps protection and receives dedicated-identity guidance before any menu or confirmations.
The managed-PostgreSQL migration check uses a real non-superuser administrator login,
proves the index creation fails without inherited owner privileges, applies the documented
grant direction, and verifies that the application cannot drop administrator-owned audit storage.
It reruns the migration twice after revoking both temporary grants, verifies the index identity
is preserved, and rejects malformed or missing indexes without changing audit history.
Foreground recovery also runs with console logging disabled and restrictive service thresholds:
the audit receipt remains visible during recovery and the service console settings are restored
before normal startup continues.

The automated restore drill uses two databases within one disposable cluster. Before production
deployment of RC.2 or later, also complete the [cross-cluster acceptance rehearsal](../../docs/database.md#cross-cluster-release-acceptance)
between separately administered staging clusters. Record destination role/ACL, authentication and
service checks there; a passing local drill does not establish those deployment-specific results.

For [RC.4 qualification](../../docs/upgrade-v0.4.0-rc.4.md#release-evidence), also run the
[BCHN scenarios](#bitcoin-cash-direct-solo) on the same commit.
For both RC.4 and the [RC.3 upgrade and soak checklist](../../docs/upgrade-v0.4.0-rc.3.md), enable the pinned Bitcoin BLAKE2b Knots regtest binary
with `MININGCORE_TEST_BLAKE2B_BITCOIND` in addition to the three standard daemon variables. Use the
checksum/version from `.github/workflows/dotnet.yml`, keep it in the isolated lab, and run the full
suite through `with-postgres.sh`. This includes uncertain wallet submissions, mempool loss,
restart/revalidation and duplicate-payment checks. Record remaining optional daemon/hardware
skips individually; a passing PostgreSQL recovery test does not replace wallet reconciliation.

For allocator qualification, after a fresh lab build run:

```bash
MININGCORE_WINDOW_SCALE=1 dotnet test src/Miningcore.Tests/Miningcore.Tests.csproj \
  --no-build --no-restore --filter FullyQualifiedName~WindowAllocationLoadTests \
  --logger 'console;verbosity=detailed'
```

The rotating workload covers 100,000, one million and ten million shares,
5,000 miners and up to 10,000 distinct fractional retargets. It checks earned
units and near-equal remainders. Compare elapsed time and allocated bytes on
the same isolated host. These are allocator measurements, not end-to-end
payout throughput or peak resident memory. Separately exercise concurrent
recording and settlement in the wallet-control suite. During scale rehearsal
record wallet admission retries, transaction and reward-policy query latency,
SOLO cleanup plans and retained rows, and relay staging fsync latency. Use an
offline copy with representative block history for resolver timing; never
run the resolver concurrently with writers or against production as a test.
Before stable promotion, repeat on the merge SHA. Capture peak process RSS
and GC pauses alongside end-to-end settlement time with concurrent intake.
Compare short and long approval chains, including an incomplete-history
refusal. In the isolated staging drill, exercise slow durable storage and
stop with both recorder and database backlogs. Record shutdown duration,
verify the restart fence for interrupted staging, then reconcile every
receipt and balance change before resuming. Keep this evidence separate
from the allocator-only results.

For PROP page deletion performance, run `python3 scripts/test-lab/benchmark-prop-pages.py`
on a disposable Docker host with the four PostgreSQL images from the operator matrix
already cached. This optional drill creates isolated containers, uses up to five million
synthetic rows per run and removes each container and its volumes on exit. It measures
the production deletion predicate, not end-to-end allocator throughput. Check TID pages,
buffers, temporary writes, transaction time and the concurrent insert; compare runs on
the same hardware. The separate managed suite verifies actual payouts and rollback.
The cursor drill runs separately on plain and partitioned tables. It consumes
100,000 locked rows, commits an eligible insert from a second connection,
then consumes only the final two original rows. The late insert, higher
height and unrelated pool must survive COMMIT on all four PostgreSQL versions.

After building the Ubuntu lab, run the Beam proof-history contention probe with
`TMPDIR=/proc DOTNET_EnableDiagnostics=0 dotnet src/Miningcore.Tests.ProcessHost/bin/Debug/net10.0/Miningcore.Tests.ProcessHost.dll beam-history`.
It archives a credited puzzle, fills eight active heights and compares four
concurrent readers with and without 4,096 overflow digests. It reports the live
managed heap after collection (whole process, not just the index). Both modes must work without writable temp storage. The
reported throughput and 99th-percentile latency cover index lookups, not native
proof verification or end-to-end pool throughput; they are not CI timing gates.

The single-node Bitcoin Core/Knots wallet fixture uses loopback RPC without
automatic peer connections, DNS seeding or fixed seeds. Disabling inbound P2P
alone does not prevent DNS lookups during these tests: a pending resolver call
can delay daemon shutdown and mask the restart/reorg being tested. Keep the
bounded graceful restart; a forced kill is cleanup, not a successful restart.
Use the pinned lab daemons; older substitutes lacking the fixed-seed switch
are not qualified and must not be accommodated by dropping the isolation options.
