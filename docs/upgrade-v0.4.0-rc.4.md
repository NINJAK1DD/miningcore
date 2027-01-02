# Upgrading to v0.4.0-rc.4

RC.4 is a release candidate. Keep v0.3.0 as the stable default. Use RC.4 only
after its tag and required assets are published. Record the [source commit](releases.md#resolve-the-release-source-commit),
archive checksum or image digest, target and BUILD-INFO. Do not deploy a moving branch or `latest`.

**This is not a binary-only upgrade from RC.3.** For example, an existing payment-enabled
LTC/DOGE SOLO/SOLO installation needs **both** `add_ordinary_reward_policy.sql` and
`add_merged_solo_entitlement.sql`. It does not need pooled route control or a winning-share
column solely for that pair. An existing custodial BCH SOLO pool stays custodial;
upgrading does not require changing miner logins or enabling direct payments.

## Before scheduling downtime

1. List every pool ID (including retired IDs), scheme, reward recipient, wallet,
   database, relay, journal, recovery path and process that can record or settle work.
   Record the original binaries and terms. Inventory open rewards and wallet batches;
   do not change fees, pool IDs, partition layouts or payout schemes on existing ledgers.
   **PPLNSBF:** If `payoutSchemeConfig` contains only `factor`, the finder bonus
   changes from 0% in RC.3 to 5% in RC.4 even with unchanged configuration.
   To preserve 0%, set `blockFinderPercentage: 0` explicitly alongside the existing
   factor in the staged RC.4 configuration. If the entire object was absent,
   both releases default to 5%. Preserve any explicit percentage. Check the
   effective terms on every host before activation; posted balances do not change.
2. Stage verified artifacts outside the active installation. Use `migrations/` from
   the archive, `/app/migrations/` from the pinned image or
   `src/Miningcore/Persistence/Postgres/Scripts/` from the matching source.
   Use `scripts/ops/` from the same revision. Never run migrations through the active symlink.
   Do not use the RC.1-only activation block.
3. Verify .NET and ASP.NET Core 10.0.16 or later within .NET 10 using the actual
   service host and account. Run `./scripts/release/check-runtime.sh . "$DOTNET_HOST"`
   from the staged archive and the [published dependency checks](dependency-security.md#published-dependency-and-runtime-acceptance).
   Update existing systemd units to `RestartPreventExitStatus=74 78 150` and reload systemd.
   Validate native hashing, [PostgreSQL TLS](postgres-tls.md) and
   `persistence.postgres.enableLegacyTimestamps` against the existing column types:
   true for timestamp without time zone, false for timestamptz. Do not convert timestamps.
4. Rehearse the full plan on a restored copy with no production sends or submissions.
   Complete [cross-cluster release acceptance](database.md#cross-cluster-release-acceptance)
   before first production activation. Verify backup restoration, authentication,
   roles, grants, ownership, database identity and service ordering. A successful
   logical restore does not authorize journal import on a copied ledger.

### Check the deployment before migration

- **BTC, BCH, LTC and DOGE relays:** [commission custodial reward terms](share-relays.md#commissioning-custodial-reward-terms)
  even without PPS. Use bind mode and a distinct random `sharedEncryptionKey` per
  publisher (at least 32 characters after trimming), matched on every receiver
  endpoint, including mining-only routes. Use distinct endpoint URLs.
  Keep root `paymentProcessing.enabled` false on the relay-only sender.
  Match pool-level `paymentProcessing.enabled` to the recorder (true for payable work),
  along with pool ID, coin, address, scheme, fees and window settings. Do not retain
  the RC.3 Bitcoin sender example's disabled pool payments for a payable route.
  For merged LTC/DOGE, including SOLO/SOLO, configure the same enabled `mergedMining`
  route on the LTC parent on every sender, recorder and payout owner, even on hosts
  that accept no miners. Match `auxPoolId`, `routeRevision` and `requireAuxAddress`.
  On a merged recorder that is not the payout owner, set root
  `paymentProcessing.enabled: true` and `paymentProcessing.paused: true`.
  Keep both pools enabled for accounting. Pooled recorders also need the
  approved `persistence.postgres.mergedMiningLedger`.
  Check RC.3 payout-only hosts for a missing route.
  Test an isolated winning block end to end and verify the recorder's reward terms
  and finder before admitting miners. For merged routes include a parent win and
  an auxiliary win; verify both stamps at the payout owner and check for holds.
  Ordinary shares can pass while a mismatched candidate is quarantined and
  blocks new wallet batches.
- **Zano:** [review every historical ID](zano-solo.md#upgrading-an-existing-installation).
  RC.4 requires explicit SOLO; RC.3's PPLNS example cannot restart as configured.
  Even one unstamped confirmed block can prevent cluster startup despite a clean
  inventory and successful migration. Check all blocks against the original terms;
  financial history without a confirmed block can also prevent reuse.
  Disable incompatible pools on every host (`enabled: false` on the pool, not just
  payment processing). Reserve the old IDs and reconcile liabilities offline.
  Never convert a pooled ID or backfill terms. For new SOLO work use a fresh pool ID,
  dedicated wallet, separate cluster, database and recovery directory. Keep mainnet
  offline pending [qualification](zano-solo.md).
- **Configuration and schema:** rehearse startup with the staged settings.
  In PPLNS and PPLNSBF an object missing `factor` (including `{}`) used 0 in RC.3
  and now defaults to 2. A missing object defaults to factor 2 in both releases.
  With unpaid work and a nonpositive historical window, stop and reconcile offline
  before scheduling a drain. More confirmations cannot fix a zero divisor.
  Never apply new defaults to past work.
  Rehearse absent, empty, factor-only and explicit zero/nonzero finder percentages.
  Check historical intent before accepting defaults. RC.4 rejects nonpositive
  factors, negative recipient percentages or totals above 100% on payment-enabled
  pools, and port difficulties outside the coin's supported target range.
  Use plain or declaratively partitioned `shares`, not inheritance children.
  Resolve incompatible layouts separately before cutover.
- **Drain time:** budget for the least mature outstanding win on each chain.
  At nominal intervals, 102 confirmations take about 17 hours on BTC/BCH or
  4¼ hours on LTC; 251 on DOGE take about 4 hours. Check the actual confirmation
  settings, daemon sync and wallet maturity. These are estimates, not deadlines.

## Database migration matrix

Select **all applicable rows**, once per affected ledger. Verify the actual schema,
not just its reported version. Use the linked procedures for commands, role changes
and ordering. Run only the chosen steps during the stopped-writer window below.
Use `psql -X -v ON_ERROR_STOP=1` on the verified database and schema; add `-1`
where prescribed, not around scripts with their own transactions. Stop on any refusal.
Never apply a directory of SQL files alphabetically.

| Starting state | Required action |
| --- | --- |
| Empty database | Import RC.4's `createdb.sql` once using the [fresh install procedure](database.md#create-and-initialise-the-database). Skip additive upgrade scripts. Still provision wallet control, pooled route control and restricted runtime grants where applicable. |
| Existing RC.2 or RC.3 | Never rerun `createdb.sql`. Verify existing protocol-2 control, ownership, audit and accounting prerequisites. Apply the applicable RC.4 changes below. |
| RC.1, v0.3.0 or older | First identify missing prerequisites in the [RC.1 matrix](upgrade-v0.4.0-rc.1.md#database-migration-matrix) and [RC.2 matrix](upgrade-v0.4.0-rc.2.md#database-preparation). Use the corresponding RC.4 files. Earlier no-SQL exceptions do not cover RC.4. |
| Interim build | Compare columns, indexes, policies and grants with RC.4 on a restore. Preserve existing receipts and decisions. Reapply the ordinary policy and Beam migrations where applicable even if preview columns exist. |

### Existing database changes since RC.3

| Applies to | Action after draining and stopping writers |
| --- | --- |
| BTC, BCH, LTC or DOGE with pool-level payments enabled; every enabled Zano pool | Apply `add_ordinary_reward_policy.sql` as table owner with `-1`. Include paused and remote settlement. Verify both the custodial-credit and unresolved-round indexes, not just column presence. Direct coinbases are not custodial credits. See [ordinary reward cutover](database.md#ordinary-reward-cutover). Migration does not authorize [Zano ID reuse](zano-solo.md#upgrading-an-existing-installation). |
| Every merged LTC/DOGE deployment, including SOLO/SOLO | Apply `add_merged_solo_entitlement.sql` to the blocks table. Never infer historical entitlements from current settings. |
| Either merged side uses PROP or PPLNS | Also apply `add_merged_winning_share.sql`. No guessed winning UUIDs. Check both pool IDs for unbound pending or quarantined rows. Merged PPLNSBF is unsupported. |
| Beam, including mining-only | Apply `add_beam_receipts.sql` using the [Beam receipt procedure](database.md#beam-receipt-storage): separate trusted administrator, `SET ROLE` to the non-superuser shares owner, then include the script in that session. Verify protected decision and hold permissions for each local and remote runtime. |
| Long pooled histories | Optional performance indexes: `add_shared_round_indexes.sql` as table owner. These do not replace the required policy migration. |

### Provisioning and inherited prerequisites

These checks apply even if a different host sends payments. For a fresh schema
verify included structures instead of replaying upgrade scripts.

- **Every pooled LTC/DOGE pair, including mixed or PPS routes:** use distinct DOGE
  IDs for pooled routes. [Reconcile shared historical IDs](merged-mining-litecoin-dogecoin.md#moving-from-a-shared-pooled-doge-id)
  without moving liabilities. After schema preparation, a separate DBA follows
  [route commissioning](merged-mining-litecoin-dogecoin.md#pooled-round-cutover).
  For both installation and upgrade, first set `miningcore.route_runtime_roles`
  to a JSON array of every actual runtime login in the same psql session.
  Run `scripts/ops/create-merged-route-control.sql` once for a new control.
  For a verified v1 or v2 control on the same ledger use
  `scripts/ops/upgrade-merged-route-control-v2.sql` instead as its original DBA
  owner. Do not reinstall an existing control. Verify commissions, trigger, function grants and round
  policies. After schema and partition changes, run `--inspect-merged-ledger`
  against the independently verified payout database. Set and compare
  `persistence.postgres.mergedMiningLedger` before activation on pooled relay
  senders, receivers, offline importers and any pooled node without a local
  payout binding. This includes a standalone SOLO/PROP pair with local
  `paymentProcessing.paused: true`. A database wallet-admission pause with the
  local processor active does not by itself require this setting. Live pure
  SOLO/SOLO is exempt from ledger approval, not route matching.
  A mismatch requires investigation, not automatic approval.
- **Candidate indexes:** every merged route, direct BTC/BCH coinbase SOLO
  (implicit or explicit BTC, opt-in BCH) and every enabled PPS pool require
  four valid, ready, unique indexes on the actual `blocks` relation. Compare keys,
  expressions and predicates with `add_auxpow_block_idempotency.sql`:
  `idx_blocks_auxpow_pool_hash`, `idx_blocks_auxpow_claim`,
  `idx_blocks_merged_parent_pool_hash` and `idx_blocks_bitcoin_direct_pool_hash`.
  The direct outbox, share accounting and ordinary reward policy do not replace
  these indexes. Standalone custodial BCH SOLO alone does not require them.
  Do not rebuild healthy indexes. If missing or incompatible, reconcile duplicates,
  rehearse and time the full rebuild on a restored copy, then apply the reviewed
  script with writers stopped and verify startup before reopening.
- **Earlier schemas:** follow the [ordered upgrade](database.md#upgrade-an-existing-database)
  for missing prerequisites. Verify `add_payout_manager_ownership.sql` for payouts
  or offline recovery and `add_share_accounting.sql` for pooled merged or PPS
  accounting. An otherwise complete older accounting schema missing arithmetic
  versioning needs the [ownership preflight and standalone migration](pps-arithmetic-migration.md#explicit-one-way-activation)
  (`add_pps_arithmetic_version.sql`), even for version 0. Do not opt into an
  arithmetic change during this cutover. Check `add_pearl_candidates.sql` if
  [enabling Pearl](pearl-pool-guide.md).
- **Wallet payout managers:** follow [wallet provisioning](upgrade-v0.4.0-rc.2.md#database-preparation)
  as a separate trusted administrator. Install `add_wallet_payout_control.sql`
  only when absent, including on fresh databases. Upgrade protocol 1 while
  paused with `upgrade_wallet_payout_control_v2.sql`. Verify existing protocol 2
  rather than reinstalling. Check `add_payout_recovery_audit.sql` for
  [guided recovery](database.md#guided-payout-ownership-recovery). Preserve
  audit history. After migration or restore rerun [restricted login and PUBLIC CREATE checks](operator-schema-privileges.md)
  for the actual wallet and recovery logins. Do not elevate the runtime role.
- **Direct BTC or BCH SOLO:** verify the existing outbox schema and follow
  [direct migration and preflight](bitcoin-direct-solo.md#database-migration)
  with `add_bitcoin_direct_solo.sql` for existing databases. No separate BCH
  schema. Keep historical wallet obligations on their original terms. A separate
  [BCH cutover](bitcoin-cash-direct-solo.md#cutover-and-rollback) requires BCHN
  29.2.0, prefixed P2PKH CashAddr, verified outputs and explicit `soloCoinbasePayout: true`.
  Do not combine a production payout-mode change with this upgrade.

## Stage and cut over

### Choose the wallet safeguard

Keep miner ingress closed and prevent wallet sends throughout recovery and settlement.
Include remote writers, fallback services and scheduled jobs. Reconcile in-flight batches
against the wallet; neither control recalls a broadcast.

- **Verified RC.2/RC.3 protocol 2:** pause database wallet admission on every
  affected ledger and verify the paused state and outstanding batches independently.
  This pause does not stop allocation or pruning. Local `paymentProcessing.paused`
  suspends classification too; it cannot be used to drain outstanding rounds.
- **RC.1, older or unverified writers:** require coordinated shutdown and independently
  verified wallet isolation. Never rely on a database pause marker these binaries
  may ignore. Prevent automatic restarts and block all paths to wallet sends outside
  the application. If isolation or safe classification cannot be proven, stay
  stopped and reconcile offline. Do not assume disabling payouts preserves accounting.

### Ordered cutover

1. **Freeze intake.** Apply the wallet safeguard above. Stop new submissions and
   relay producers. Suspend allocation and pruning on every affected ledger;
   finish in-flight submissions, flush recorders and preserve every journal.
   If recording and settlement share a process, shut it down cleanly with
   ingress closed and verify the last accepted work against the ledger.
2. **Stop before import.** Stop all writers, including classifiers and allocators.
   Verify shutdown, then back up the original ledger, journals and recovery state
   before any import. Verify the backup. Use the original release's offline recovery procedure
   on the original ledger and configuration for outstanding journals, including
   unstamped and version 1 receipts. Run only the one-shot importer during recovery.
3. **Reconcile before settlement.** Verify import completion, shares, winning
   proofs, round cutoffs, PPS liabilities, fees, balances and receipts against
   independent evidence. Run `scripts/ops/check-ordinary-reward-cutover.sql` with
   the expected database and each affected pool ID per [ordinary reward cutover](database.md#ordinary-reward-cutover).
   Check the [merged inventory](merged-mining-litecoin-dogecoin.md#pooled-round-cutover)
   for both IDs. Pending rows require a drain, not migration. Incomplete journals,
   duplicate credits, disputed receipts or ambiguous entitlements block automatic
   settlement. Keep affected writers stopped and reconcile offline. Never fabricate a stamp.
4. **Drain on the original release.** Only after reconciliation, allow the original
   classifier and allocator to settle verified rounds under their original terms.
   Keep ingress closed and wallet sends blocked. Do not run an importer concurrently.
   Keep relay producers stopped. Block direct and proxied Stratum access outside
   the service and verify no connected miners. Keep the original daemons available.
   Start only the original settlement service under the wallet safeguard above,
   with local processing active. If it also runs listeners, verify isolation before
   starting it. If isolation cannot be guaranteed, stay stopped and reconcile offline.
   Wait for definitive confirmation or orphaning. Account for open reward windows
   separately; a clean block inventory does not discharge unpaid work.
5. **Stop all writers again.** Independently verify that miners cannot submit and that
   recorders, relays, recovery importers, payout owners and maintenance jobs are
   stopped. Repeat the inventories with writes stopped. On any nonzero exit,
   ambiguous ownership or unexplained difference, stop and reconcile. Take and
   verify a final backup of the database, roles and ACLs, wallet state, configuration,
   journals, archives, manifests and terminal recovery state. Preserve original
   paths and the previous build. Keep keys, addresses and raw logs private.
6. **Apply the selected plan** from the [matrix](#database-migration-matrix).
   Check each change on the approved database. Reconcile any partial migration
   before retrying. Do not bypass missing columns, invalid indexes or holds.
   Verify the offline import role's [locking and manifest permissions](database.md#upgrade-an-existing-database).
7. **Activate together.** Deploy the same verified build to senders, recorders,
   recovery tools and payout owners while stopped. Never run old and new writers
   together. Keep persistent mounts and protected configuration. Verify authenticated
   [PPS and custodial relay settings](share-relays.md#required-pps-transport-protection-and-upgrade),
   share partitions, reward terms, identities and the actual PostgreSQL backend.
   Keep [Zano SOLO-only](zano-solo.md) in a separate cluster; disable unqualified
   pools, never convert a pooled ledger. Beam requires wallet validation even
   without payouts and durable admission on the payout ledger; Beam relay senders
   need `shareRelay.persistBeamCandidates`.
8. **Verify before reopening.** Start with listeners isolated and wallet admission paused.
   Verify the service version, database identity, daemon sync, operator permissions, payout ownership,
   startup checks and balances against inventory. Test work delivery and accepted
   shares before reopening traffic. Verify the isolated relay winner test passed
   with the deployed terms. Only an authorized operator may resume wallet
   admission after reconciliation. Neither pause recalls a send or stops direct
   coinbase rewards.

## Stop and rollback

On a failed check, stop admission and preserve evidence. Stop all writers before rollback.
Keep verified protocol-2 admission paused. For older or unverified targets,
enforce coordinated shutdown and independently verified wallet isolation;
never rely on the pause marker during rollback. Follow the
[coordinated rollback procedure](emergency-wallet-stop.md#coordinated-installation-upgrade-and-rollback).
Do not downgrade a writer with outstanding RC.4 rewards, receipts or holds.
Reconcile all effects since backup against chain and wallet history before
deciding whether a restore is safe. A binary rollback cannot reverse a payment.
Do not drop controls, rewrite journal identities or restore only the database
over a newer wallet. If compatibility is unproven, remain stopped and repair
forward. Rehearse any rollback with all writers stopped and recheck permissions,
ledger bindings and balances before reopening.

## Production soak checklist

Start a fresh observation window when RC.4 is deployed. Record the exact SHA,
UTC start, topology and comparable RC.3 baseline. Before opening traffic, set
numeric limits for reject rates, unexplained disconnects, memory growth,
submission latency and database disk runway. Record measurements against
those limits. Review at **72 hours** and again at **seven days**.
Keep sanitized counts and document any unexercised path; elapsed time alone is not approval.

- [ ] Compare accepted, stale, rejected and duplicate shares per pool, first jobs,
  rapid reconnects, authorization, proxy attribution and VarDiff up/down.
  Investigate startup null references, repeated broadcast errors, admission leaks,
  unexpected bans, peer-drain timeouts or lost work on healthy connections.
- [ ] Track CPU, memory, disk runway, database growth, daemon RPC and submission
  latency under representative block sizes. Check notifications and verify no
  unexplained restarts or persistent relay/journal backlog.
- [ ] Reconcile each parent and auxiliary candidate, finder, historical balance,
  fee, payment and batch. Investigate stuck rounds, quarantines and unknown outcomes.
  A receipt can commit before its batch closes. Use the
  [read-only reconciliation report](emergency-wallet-stop.md#read-only-reconciliation-evidence-report).
  Never replay a send or release ownership based on a receipt alone.
- [ ] Verify custodial BCH continues normally. For separately approved direct
  deployments compare decoded coinbase outputs, maturity and reorg handling
  against reservations with zero duplicate wallet payments. If no eligible win
  occurs, note the gap and exercise it in isolation, not with production funds.
- [ ] Restore a post-migration backup on a separately administered staging
  PostgreSQL cluster. Verify roles, service startup, journal safeguards and
  [cross-cluster recovery](database.md#cross-cluster-release-acceptance).
  A same-cluster restore is not equivalent.
- [ ] Stop promotion on unexplained differences, repeated service failures, lost
  work, breached limits or unsuccessful recovery. Reconcile before rollback;
  repeat affected checks and restart the soak after behavior-changing fixes.

## Release evidence

Before tagging, rerun the [full lab](../scripts/test-lab/README.md#run-the-suite)
on the exact release-preparation commit as landed on `dev` with disposable PostgreSQL,
BTC, LTC, DOGE and pinned Knots. Include the [BCHN suite](../scripts/test-lab/README.md#bitcoin-cash-direct-solo)
with all eight standard and five near-limit scenarios. Check required tests actually
ran; record versions, skips, TRX digests and sanitized ledger evidence. Verify
Linux, Windows, packaging and container checks. Record the full landed SHA
(merge, squash or rebase) and use that same SHA for qualification and tagging.
Do not substitute the PR head, a synthetic PR merge or a later branch tip.

After publication verify the GitHub prerelease, checksums, BUILD-INFO, executable
identity and immutable image digest against the recorded commit. Confirm stable
aliases did not move. This checklist does not authorize a tag, production cutover
or stable promotion.
