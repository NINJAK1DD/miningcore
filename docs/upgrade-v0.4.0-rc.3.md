# Upgrading to v0.4.0-rc.3

RC.3 is a release candidate, not a stable release. Quick starts still select
v0.3.0. Use RC.3 only when its tag and required assets are published. Record
the exact commit, archive checksum or image digest; don't deploy a moving branch
or the container's `latest` alias. See [choose a version](releases.md#choose-a-version)
and [resolve the source commit](releases.md#resolve-the-release-source-commit).

## Pick the right database path

| Starting point | What to do |
| --- | --- |
| Working RC.2 or post-RC.2 dev build with verified RC.2 schema | **No new database migration from RC.2.** Do not rerun `createdb.sql`, replay earlier migrations or reinstall wallet control. Preserve protocol-2 state, role identities, journals and receipts. |
| Fresh database | Import **RC.3's** `createdb.sql` once. Wallet payout managers also require separate administrator provisioning; the fresh schema alone does not install wallet control. |
| RC.1, v0.3.0, older or pre-RC.2 interim build | Follow the [RC.2 database matrix](upgrade-v0.4.0-rc.2.md#database-preparation) for your verified starting state. Read RC.2 artifact instructions there as referring to RC.3 files. Do not use the RC.1-only activation block. |

If a dev checkout's schema or wallet-control protocol is uncertain, inspect it
on a restored copy before selecting a row. A commit date is not schema evidence.

RC.3 ships checks for legacy PostgreSQL `PUBLIC CREATE` and restricted financial
logins. On a restored copy, follow the [role preflight and acceptance procedure](operator-schema-privileges.md)
using actual login roles and the intended database. Rehearse the atomic provisioning
recipe if a role needs changing. On a refusal, stop and inspect ownership,
memberships and grants; do not give the application administrator privileges,
blindly revoke from unrelated users, or run grant scripts as a general migration.

## Inherited RC.2 prerequisites

**Beam operators moving beyond RC.3:** the post-RC.3 implementation requires a
`wallet` daemon endpoint even with payouts disabled. Before upgrading, verify
that the wallet can validate miner addresses and reports the intended network.
If the validator is unavailable, restore wallet access and retry login; this is
not evidence of an invalid miner address. See the [release notes](releases.md).

Use verified RC.3 artifacts with the [staging checks](upgrade-v0.4.0-rc.2.md#select-and-stage-the-candidate)
and [controlled startup checks](upgrade-v0.4.0-rc.2.md#controlled-startup-acceptance-and-rollback).
These requirements apply to fresh and direct upgrades as well as commissioned RC.2 pools:

- Verify both .NET and ASP.NET Core 10.0.15 or later within .NET 10 on the service host.
  Run the [published-dependency smoke checks](dependency-security.md#published-dependency-and-runtime-acceptance);
  a successful build alone does not establish the running service's dependencies.
- Match `persistence.postgres.enableLegacyTimestamps` to the existing schema:
  true for legacy timestamp without time zone, false for timestamptz. Do not convert
  timestamps during cutover. Verify [Npgsql 10 transport policy](postgres-tls.md).
- For PPS relays verify the recorder, share partitions, shared accounting database,
  bind mode and matching random keys of at least 32 characters on both endpoints.
  Replace placeholder keys before startup; follow the [authenticated relay rollout](share-relays.md#required-pps-transport-protection-and-upgrade).
- Verify native hash support on the target host; affected Blake3 and keyed Blake2b
  pools cannot use the legacy bundled Windows DLL.

## Stage and cut over

1. Inventory all processes sharing the database or wallets. Preserve the current
   service definition, configuration, journals, wallets and versioned rollback
   target. Protect credentials; do not attach them to a public soak report.
2. Stage the verified archive separately; compare its target, BUILD-INFO and
   binary identity. For source, build the immutable tag commit for the host. For
   containers, verify the versioned digest and revision and retain protected
   mounts. RC.3 refreshes container base digests, not the .NET servicing floor.
3. Rehearse a fresh install and the applicable upgrade/restore in isolation.
   Complete cross-cluster release acceptance before first production activation.
   Use the [separately administered staging-cluster procedure](database.md#cross-cluster-release-acceptance)
   or document why prior equivalent evidence still applies. The later soak checks
   a fresh post-migration backup; it does not defer this pre-activation gate.
   Pause new wallet admission where applicable and reconcile in-flight batches.
   Stop and independently verify all database writers and payout-capable processes
   are stopped before migration or activation. Take a fresh
   restorable backup, including role/ACL information. Never run old and new
   payout owners together. Follow the [coordinated startup and rollback procedure](emergency-wallet-stop.md#coordinated-installation-upgrade-and-rollback).
4. Deploy the same validated binary to all participating nodes while stopped.
   Then start with the existing configuration. Verify service
   identity, daemon sync, proxy attribution, healthy shares, wallet state and
   parent/aux accounting before an authorized operator resumes wallet admission.
   A pause does not recall a submitted send or stop direct SOLO coinbase rewards.

Rolling back to a commissioned RC.2 needs no down-migration: switch the binary
or pinned image with participants stopped. Keep verified grants and audit history;
do not undo restricted-role hardening. Reconcile wallets, batches and journals
before coordinated restart. Do not assume that swapping a binary reverses a send.

## Soak checklist before stable

Start a new observation window **when RC.3 is deployed**, not when RC.2 was
installed. Record UTC start, release identity, topology and comparable RC.2
baselines. Review at **72 hours** and again at **seven days**. Keep the evidence
private or aggregated; green CI and elapsed time alone are not acceptance.

- [ ] Verify jobs and accepted shares through the real proxy on BTC SOLO and
  LTC/DOGE merged mining (or the deployed topology). Compare disconnects,
  reject rates, job delivery to healthy miners and parent/aux records to baseline.
- [ ] Separate ordinary idle evictions (best-effort `miningcore_stratum_admission_total{outcome="idle-timeout"}`)
  from expired peer drains (`miningcore_stratum_connections_admission_total{reason="peer-drain-timeout"}`).
  Cross-check the Info log `Worker disconnected: idle timeout exceeded`; a missing
  counter increment is not proof there was no eviction. After observed EOF the socket has a five-second grace; the admission slot is
  not released until owned work finishes. Check that occupancy recovers and
  investigate repeated broadcast errors or stuck dispatches, not just counts.
  See [Stratum admission](stratum-connection-admission.md#after-a-miner-closes-its-sending-side).
- [ ] Reconcile wallet history, outstanding batches, shares and any block or
  payment for each pool. Distinguish no-work cycles from actual settlement.
  A receipt can commit before its wallet-control batch closes. Check whether
  that same batch completes normally; investigate persistent outstanding batches
  using the [read-only reconciliation evidence report](emergency-wallet-stop.md#read-only-reconciliation-evidence-report).
  A receipt alone is not a reason to replay a send or mark a batch reconciled.
  If no eligible SOLO block occurs, record that limitation and exercise settlement
  on an isolated private chain; never manufacture a production payout or replay
  a share because its acknowledgement was lost.
- [ ] Restore a **post-migration backup** on a separately administered staging
  PostgreSQL cluster. Complete [cross-cluster release acceptance](database.md#cross-cluster-release-acceptance):
  verify destination roles/ACLs, restricted logins, authentication, TLS and service
  ordering, and record rollback and wallet reconciliation results. A same-cluster
  restore is not equivalent. If reusing a prior equivalent rehearsal, record its
  evidence and why the recovery path and destination configuration are unchanged.
- [ ] Stop promotion on unexplained accounting differences, lost jobs, sustained
  admission exhaustion after work completes, unsafe role acceptance or failed
  restore. Preserve evidence and reconcile before rollback. A behavior-changing
  fix needs a fresh targeted soak; do not mark these gates complete from PR CI.

For release qualification, use `scripts/test-lab/README.md` from a source checkout
of the selected commit (the lab is not shipped in the archive). Run the suite
with disposable PostgreSQL, BTC/LTC/DOGE and the checksum-pinned Knots regtest.
Record the tested commit, failures and skips; repeat against the selected merge
commit before tagging. After publication verify package identities and confirm
that stable aliases did not move. No live soak or stable promotion is implied by this guide.
