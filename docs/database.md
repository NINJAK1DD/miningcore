# Database setup and upgrades

Wallet payouts require the separately administered, initially paused
[database emergency wallet control](emergency-wallet-stop.md). Apply its migration
after normal schema setup, then complete the coordinated rollout before resume.

For authenticated remote connections, configure `sslMode: "VerifyFull"` using the
[PostgreSQL TLS policy and migration guide](postgres-tls.md). Legacy `tls: true`
encrypts traffic but does not authenticate the server certificate with Npgsql 9.

Miningcore's database contains financial accounting state. Use the procedure matching the task;
do not improvise SQL from another section during an incident.

| Task | Section |
| --- | --- |
| Create a database | [New installation](#new-installation) |
| Back up or restore | [Back up and restore](#back-up-and-restore) |
| Apply release migrations | [Upgrade an existing database](#upgrade-an-existing-database) |
| Change ordinary reward terms or upgrade from RC.3 | [Ordinary reward cutover](#ordinary-reward-cutover) |
| Recover after disk exhaustion | [Recover after disk exhaustion](#recover-after-disk-exhaustion) |
| Import a recovery journal | [Inspect and import a recovery journal](#inspect-and-import-a-recovery-journal) |
| Reconcile a fatal recovery latch | [Reconcile fatal share-recovery state](#reconcile-fatal-share-recovery-state) |
| Recover payout ownership | [Recover payout-manager ownership safely](#recover-payout-manager-ownership-safely) |
| Reconcile a wallet submission | [Reconcile a Bitcoin-family payout](#reconcile-a-bitcoin-family-payout) |
| Inspect routine accounting state | [Routine inspection](#routine-inspection) |
| Partition a large shares table | [Advanced share-table partitioning](#advanced-share-table-partitioning) |

Start with [Troubleshooting](troubleshooting.md) when the failing boundary is not yet known.

## Ordinary reward cutover

**After RC.3:** existing PostgreSQL deployments with pool-level payment processing
enabled for BTC, BCH, LTC or DOGE need the new nullable `blocks.ordinaryrewardpolicy`
column and the custodial credit and unresolved-round indexes, even if the cluster
wallet is paused or runs separately. Fresh databases created from this revision
already include them. Reapply the migration even if a preview added the column.
Earlier release matrices do not cover this change. Direct coinbases are excluded.

1. Before scheduling downtime, inventory **every affected pool ID**, including
   retired IDs and ordinary pools that later enabled merged mining. Use the actual
   ledger, original schema and a role with unfiltered visibility. Confirm database,
   search path and exact pool ID against configuration and backups; a typo or
   empty copy can also return zero rows. From the verified archive or source root:

   ```console
   psql -X -v ON_ERROR_STOP=1 -d miningcore -v expected_database=miningcore -v pool_id=ltc -f scripts/ops/check-ordinary-reward-cutover.sql
   ```

2. The [read-only inventory](../scripts/ops/check-ordinary-reward-cutover.sql)
   lists duplicate credited heights and ordinary and merged pending and quarantined
   rows even without any prior payment.
   A nonzero exit is a **stop**, not permission to change schemes. Follow the
   [ordered cutover](upgrade-v0.4.0-rc.4.md#stage-and-cut-over). Prevent wallet
   sends, close ingress and flush in-flight work. Stop writers and allocators,
   verify a backup and import any journals offline on the original release.
   Database wallet pause alone does not stop allocation or pruning. Reconcile
   the complete work and round boundaries before allowing the original payout
   writer to settle verified wins with ingress and sends still blocked.
   For unknown or disputed terms reconcile the proof,
   miner work, fees, balances, balance changes, payment batches and wallet receipts
   against independent records. Do not copy today's fingerprint into historical
   rows, delete evidence or pay again. Keep disputed pools stopped. For duplicate
   paid heights, follow [historical credit reconciliation](#historical-credit-reconciliation)
   before allowing any further classification or allocation.
3. Before upgrading or changing terms, stop all writers, repeat the inventory,
   check [merged conflicts](merged-mining-litecoin-dogecoin.md) separately, and
   verify a restorable backup. A clean block inventory does not discharge PPS
   liabilities or unallocated work in an open PROP or PPLNS window. Reconcile
   those separately; use a distinct pool ID for new work if necessary, preserving
   the old ledger and outstanding entitlements.
4. As the table owner on the approved database, apply the additive migration
   from the new archive (source: `src/Miningcore/Persistence/Postgres/Scripts/`):

   ```console
   psql -X -1 -v ON_ERROR_STOP=1 -d miningcore -f migrations/add_ordinary_reward_policy.sql
   ```

   If migration or startup reports incompatible indexes, keep writers stopped.
   On the approved schema inspect both definitions and their build state:

   ```sql
   SELECT indexrelid::regclass, indisvalid, indisready, indimmediate,
          pg_catalog.pg_get_indexdef(indexrelid)
   FROM pg_catalog.pg_index
   WHERE indrelid='blocks'::regclass;
   ```

   Compare `idx_blocks_custodial_credit` and `idx_blocks_round_unresolved` with
   the shipped migration, including key order and partial predicates. A name
   match alone is insufficient. Have the table owner review conflicting names,
   dependencies and duplicate rows, then rebuild only incompatible indexes
   using the exact migration definitions in a tested maintenance transaction.
   Reapply the migration and verify startup while still paused. Never drop
   unrelated objects or relax a predicate to make the check pass.
5. Upgrade senders, recorders, recovery tools and payout writers together.
   On custodial [relay senders](share-relays.md#commissioning-custodial-reward-terms),
   match pool payment enablement to the recorder; disable only cluster payouts
   on the edge. Verify the authenticated route with an isolated winning block.
   Verify pool ID, coin, scheme, window factor, finder bonus and fee recipients
   match on all hosts. Version 2 fingerprints include recipient address, type,
   percentage and whether the pool retains that fee. Reordering the same entries
   is harmless; changing the pool address so a recipient becomes external is not.
   Both merged stamps bind both pools' terms, route revision and auxiliary address
   requirement, even for SOLO/SOLO. Restart with sends paused. Unknown or
   mismatched outstanding terms block startup; later imports also prevent
   automatic allocation of that reward and new wallet batches. Restore the
   original verified terms to drain stamped candidates. Recheck the inventory
   and reconcile balances before resuming. After restore preserve stamps exactly;
   never downgrade to an unaware writer with unresolved rewards.

**If journal import stops:** keep the journal, terminal state and backups intact.
For a version 2 mismatch restore the original coin templates and payment settings
for every involved pool, including both sides of each merged route, before retrying
`-rs`. The offline reader checks these terms before importing; it does not start
wallets. Missing or version 1 terms cannot establish the effective fees. Drain
those journals on the previous compatible release **before** cutover. If already
upgraded, use an isolated pre-upgrade restore and reconcile against the active
ledger, including any intervening credits and sends. Never replay a send, edit
the journal or backfill a fingerprint to bypass a hold. Existing paid history
is retained and still protects the credited height.

BTCB2B and BTRE PPS block-only records (`bitcoin-direct`) are not custodial
BTC/BCH/LTC/DOGE stamps. For those four protected coins, new candidates mined
with pool payments disabled carry explicit mining-only evidence through relay
and journal import. Recover with the same pool ID, coin and disabled settings.
That evidence never authorizes payment. It is not a substitute for missing
historical terms. Reconcile any such unallocated rows before enabling payments.

### Historical credit reconciliation

For `merged-conflict:relay-terms:` markers, first consult the
[offline relay hold procedure](share-relays.md#resolving-a-relay-reward-hold).
It applies only to reviewed nonpayable markers, not historical double credits.

Startup and the per-pool inventory count confirmed credits **and** quarantines
that retain an allocated outcome, including unstamped history. A successful
schema migration alone cannot clear these checks: the global unique index only
covers stamped confirmed rewards. A duplicate is not evidence that a specific
miner was overpaid, or that a transfer failed.

1. Freeze intake, recovery, accounting and sends for affected ledgers, including
   remote writers. Preserve immutable backups, journals, control state, wallet
   receipts and the inventory for each ID on both sides of any route. Work on
   an isolated restore with no wallet send access.
2. For each height match every proof and daemon outcome to the original terms,
   shares and round boundaries. Trace miner and fee allocations through balance
   changes, balances, batches, payments and independent on-chain confirmations.
   Include later rounds that may have consumed the same work. Record every
   outstanding entitlement and every prior debit. An uncertain send is not a
   failed send. Do not retry it.
3. Require an independent accounting review of the evidence and repair plan.
   Where a verified pre-incident backup exists, rehearse reconstruction in
   isolation, accounting for all subsequent legitimate work, credits and
   confirmed debits without broadcasting transactions. Compare per-miner
   totals, fees and wallet liabilities with the reviewed ledger. Preserve the
   original history separately. Never orphan a paid row, edit stamps, delete
   a quarantine or invent a waiver to get past startup.
4. If exact reconstruction is impossible, keep the old ledger frozen read-only.
   There is no automatic override. Reconcile all obligations independently
   before a separately approved fresh deployment on an empty verified ledger
   with distinct pool IDs. Do not silently transfer or discard balances.
5. Before reopening, require signed-off reconciliation, a tested rollback
   backup, clean inventories on the target, verified ledger bindings and a
   paused startup. Recheck outstanding batches against the wallet. If any
   evidence disagrees, stop and retain both copies; never run two writers or
   roll back past a send without accounting for it.

### Beam receipt storage

This is a **post-RC.3** requirement for Beam, including mining-only pools. Fresh
databases created with this revision already have the inbox. For an existing
Beam pool, stop every recorder, relay sender and payout writer sharing the
database, take a verified backup, and reconcile outstanding legacy journals
before enabling the new writers. Older binaries do not honor inbox holds;
do not mix versions or switch the writer back with unresolved receipts.

Use the migration from the same revision as the new executable, not from an
RC.3 archive. Connect to the intended database with `psql -X -v ON_ERROR_STOP=1`
as a separate, trusted database administrator, then `SET ROLE` to the non-superuser
owner of `shares` and run `\i /absolute/path/to/add_beam_receipts.sql` in that session.
Repeat this step for earlier development schemas too. The nullable
`beam_receipt_windows.soloallocation` records whether each new allocation was
independent of shared history, in the same transaction as the reward. A NULL
on a booked height means the old policy is unknown, not SOLO. Never infer
it from the current configuration or backfill it to bypass a hold.
The migration switches back to the administrator inside its transaction to create
the decision store. Grant the runtime schema USAGE, SELECT on decisions and
SELECT, INSERT on holds. Registration is append-only; do not grant TRIGGER,
UPDATE, DELETE, TRUNCATE, schema CREATE or ownership. Use these same grants
for a distinct remote runtime login. A missing database reservation still
refuses new Beam work; other coin families are unaffected.
Row-level security restricts new holds to ledgers in which the caller can
insert proof claims. Do not grant a runtime login privileges on another
ledger's claim table, BYPASSRLS, or ownership of the control schema.
If an earlier development build already recorded operator decisions, stop and
reconcile those records against independent evidence; do not copy runtime-owned
approvals into the new store or delete them just to pass the migration.
For a historical development install using the standard public schema:

1. Stop all writers. Export each nonempty legacy decision with its exact
   pool/proof/claim keys and `jsonb_build_array(resolution,resolutionaudit)`.
   Save the original privately with backups. Independently reconcile chain,
   wallet batches, balances and remaining share weight. Do not approve a case
   while its ledger effects (including rejected deferred weight) remain uncertain.
2. In a fresh independent administrator session use the reconciliation
   transaction below, through the case settings. Bind each original proof first
   using the restricted binding procedure below. Set `beam_case.block_id` and
   `beam_case.previous_marker` to the independently verified block ID and its
   exact pre-import confirmation marker. Set `beam_case.previous_status` from independent evidence of
   the block's status at the historical decision (not its status after a restore).
   If an older archive lacks that status, repeat the archive procedure with a fresh case UUID
   and the same original binding and verdict. This appends evidence without replacing the original.
   If the prior status cannot be established, leave the hold in place. Set `beam_case.legacy_record`
   to the exported two-element JSON array. Include the independently adjudicated
   verdict and evidence digest. **Instead of the resolver**, include
   [archive-beam-legacy-decision.sql](../scripts/ops/archive-beam-legacy-decision.sql).
   Grant the shares owner USAGE on `miningcore_beam_control` and SELECT on
   `miningcore_beam_control.legacy_archive`; dry-run, then commit each reviewed case.
3. Rerun the standalone migration. An absent archive entry or changed original
   stops the transaction; successful migration retains the historical record
   and independent decision. An overturned historical verdict is archived but
   **not** activated: the migration registers a wallet hold instead. Run the
   proof-verified resolver below with the archived verdict; a verified unpaid
   orphan accepted on review returns to normal maturity processing, not directly
   to balances. Do not clear the old fields by hand. If an earlier development
   build already imported an overturned verdict, keep writers stopped and
   reconcile on a restored pre-import backup, including all subsequent wallet
   batches and balances; never restore an old balance database over a live one.

**If the migration reports an unbound historical Beam rejection:** a released
block at the same height might be a different proof. Keep writers stopped.
For the standard public ledger, use the transaction below on a restored copy:
select the non-superuser shares owner with `SET LOCAL ROLE`, supply
`beam_case.database`, `pool`, `proof`, `claim`, `block_id` (all prefixed
with `beam_case.`), `beam_case.original_claim` as described below, and
`beam_case.proof_hex` (the original 224 hex characters: solution then nonce).
Include [bind-beam-legacy-claim.sql](../scripts/ops/bind-beam-legacy-claim.sql)
instead of the resolver. Dry-run with ROLLBACK and inspect the resulting
binding **before** rolling back; repeat with COMMIT after verification.
The helper accepts a missing or deleted ID. To replace a still-live, independently
disproved ID, explicitly set `beam_case.previous_block_id` to that exact ID;
an existing competing claim is never overwritten. For an exact raw duplicate
whose claim is already correctly bound or still unbound, set
`beam_case.duplicate_block_id` to the independently verified orphan ID.
It identifies evidence, not permission to replace a different live binding.
For a duplicate
of a confirmed released commitment, the helper can supersede the named locator
only if the duplicate is an unpaid orphan with the original receipt attribution
and no independent binding. Both block rows remain intact. Inspect
`beam_proof_claims.legacysupersession` for the previous and canonical IDs,
actor and time; the final protected decision also records the preserved ID.
Do not delete the orphan to make a migration pass. The helper retains the
private original receipt fields so migration can verify them again against the
current block, including when a previously bound row still exists. Despite
their historical names, `legacyproof`, `legacyoriginal` and `legacyweighttext`
also store the verified witness for present-day resolutions.
It only binds a matching receipt. For a confirmed released candidate it
checks the stored commitment, not the public header hash. Rerun the migration.
If the exact receipt or matching block is unavailable, preserve the backup and
leave the writers stopped; do not guess an ID or remove a hold by hand.

**Stale protected decision:** rebinding does not move an earlier decision to
the new block. If the audited block ID differs, or rejected deferred credit
is still eligible for payout, keep all writers stopped and preserve the original
decision. Reconstruct the case on a restored pre-decision backup, reconcile all
subsequent balances and wallet sends independently, and verify migration before
activation. This also applies to an older imported verdict without a protected
block ID and marker: repeat independent archival review on the pre-import
backup rather than deriving missing evidence from mutable production rows.
If the backup already contains an archive entry without a block ID or marker,
run the archive procedure on that restored copy with a **new case UUID**, the
same original verdict, and independently verified binding evidence. It can
append one binding review linked to the digest of the original audit. It cannot
replace the original evidence, change the verdict, or replace a prior supplement.
Never edit the protected decision or replay a wallet send to clear it.

Each pool belongs to its registered ledger: the logical key is the ledger plus
pool ID. Installation binds the protected ledger name to the physical claims
table. Renaming a schema does not change that identity, and a writer for an
independent ledger cannot register a hold in this one. Missing registration
blocks admission. Stop writers and restore the original schema name before
running migration or public-schema reconciliation. For upgrades from builds
predating registration, restore the original names **before the first registry
installation**; never register a copy or transfer decisions to clear a hold.
If more than one unregistered claims table could be the historical ledger,
installation refuses even when the visible copy has identical claim keys.
This also applies before the first protected hold has been backfilled.
Keep writers stopped and identify the original from independent backups;
do not discard holds or register whichever copy happens to be visible first.

For **two genuinely independent pre-registry ledgers** in the same database,
stop both ledgers' writers, verify the original schemas and their histories
against separate backups, and record each schema-qualified claims table's
physical OID in that same database (`SELECT 'schema.beam_proof_claims'::regclass::oid`).
In a fresh administrator migration session, before running the first ledger's
normal migration, set `miningcore.reviewed_beam_ledger_pair` to the exact
two decimal OIDs as `'FIRST,PEER'` (no spaces). This is not a force switch:
both tables must be ordinary unfiltered tables with positive, disjoint
pool/proof evidence. The administrator locks the reviewed pair; the restricted
ledger role must have schema usage and be able to read the peer's pool and proof
keys, not write them. A missing privilege, ambiguous third ledger, empty
history, or overlap stops registration. Restore any temporary read grants
after review. Use a fresh session without the setting for the second
migration; verify both registry mappings and both hold reports before restarting.
Never reuse OIDs after a restore.
If the peer was genuinely never used, keep both writers stopped and retain a backup. Verify
that its claims, blocks, shares, balances and receipt history contain no Beam work, and that
there are no protected holds, decisions or registry entry for it. In a restored rehearsal,
move that unused claims table (and its indexes) to a separate archival schema under a
different table name. Register the populated original, then run the unused ledger's own
migration to create its fresh claims table. Verify both mappings before restarting.
An empty table by itself is not evidence that a ledger was never used.
The resolver binds its work to the registered public ledger using temporary
security-invoker views. A concurrent schema rename cannot redirect a write to
a replacement table. No write permission on PostgreSQL catalogs is needed.
If the identity cannot be verified, stop: use the
original ledger and an authorized database administrator, not broader runtime
privileges. A deleted historical block ID alone is not evidence for a new
binding; independently identify both the canonical block and the raw orphan.

Stop Beam writers during the validator upgrade. The installer grants the
ledger role execution explicitly. For a separate, restricted wallet login,
the administrator must also grant the exact validator signature (substitute
the actual role for `beam_wallet`):

```sql
GRANT EXECUTE ON FUNCTION miningcore_beam_control.valid_decision(jsonb,smallint,jsonb,jsonb,jsonb[]) TO beam_wallet;
```

The recorder, wallet login and hold report must see unfiltered shares, blocks,
claims, receipt inbox, gate and windows in the same registered schema.
For custodial LTC/DOGE, check [historical round conflicts](merged-mining-litecoin-dogecoin.md)
before changing payout schemes or restoring a journal. Preserve the blocks,
shares, balances, balance changes, fees and payment history together. Late
confirmed wins can require reconciliation even after moving to SOLO. A
concurrent candidate that changes a protected SOLO effort window causes
the allocation and pruning transaction to retry, not a second payment.

Reward allocation, wallet admission and post-send persistence must agree on
the claims, balance, miner settings, balance history, payment and payment-batch
tables. If a wallet send succeeded but its ledger cannot be verified for the
debit, retain the outstanding batch and reconcile the wallet receipt. Do not send again.
Use PostgreSQL's round-trip float output (`extra_float_digits > 0`) for every
Beam connection. Matching pool IDs alone do not identify a ledger. A search path
that selects another schema's shares or blocks is refused even if the login
can read both schemas. Active row-level security on any of these relations is refused: a
hidden share must not be mistaken for withdrawn credit. Keep the protected
hold policies intact; do not grant superuser or BYPASSRLS to make a check
pass. A restore that reintroduces withheld weight reopens the hold; ordinary
shares already consumed by a completed payout must not be recreated. A restored
ordinary share still in a payout window must match the reviewed proof, finder,
source, timestamp and assigned weight exactly once. A changed ordinary proof
commitment, duplicate or mismatch keeps the wallet on hold. On first ledger
registration, historical holds must match claims in the ledger being registered.
Restore the original identities on a backup if this check fails; do not remove
holds or change registration order to force the upgrade through.

Allow a maintenance window for the partial index on existing shares. The Beam
origin and payout process must use this same database; a relay sender must
set `shareRelay.persistBeamCandidates` to `true`. Despite the historical flag
name, **all Beam credit is recorded at origin**. An ordinary Beam share is
acknowledged only after its ledger transaction commits; it does not enter the
PUB relay or the recovery inbox. Other families keep their existing relay and
journal policies. Intake refusal before admission is retryable on the same
active job. Do not retry an uncertain commit or a submission with a lost reply.
Keep the candidate inbox private: its records can
contain miner addresses and connection metadata.

If startup reports **legacy Beam candidate overlaps untagged share credit**,
do not start a financial writer or external exporter against that ledger.
On a restored copy, inventory each affected height for the configured pool:

```sql
SELECT b.id, b.blockheight, b.status, count(*) AS untagged
FROM blocks b JOIN shares s ON s.poolid=b.poolid AND s.blockheight=b.blockheight AND s.miner=b.miner
WHERE b.poolid=:'beam_pool' AND s.beamproof IS NULL AND
  ((b.status IN ('pending','quarantined') AND (b.transactionconfirmationdata=b.blockheight::text
       OR b.transactionconfirmationdata ~ '^[0-9a-fA-F]{64}$')) OR
   (b.status='confirmed' AND starts_with(b.transactionconfirmationdata,'beam-released-v1:')
       AND s.created=b.created AND s.networkdifficulty=b.networkdifficulty AND s.source IS NOT DISTINCT FROM b.source))
GROUP BY b.id,b.blockheight,b.status ORDER BY b.blockheight,b.id;
```

Reconcile the archived node/wallet proof, original finder, assigned weight,
source journals and already-paid balances. RC.3 may retain only a digest of
the solution rather than the nonce and solution. A height, miner name or
matching difficulty alone does not identify a statistical row. Preserve
ambiguous evidence and leave the affected pool disabled; do not bulk-delete
shares, mint replacement credit, or invent proof keys to clear this gate.
Historical settled blocks or shares from other miners at that height do not
by themselves prevent startup. An earlier development build could leave a confirmed
released receipt beside untagged restored credit. The migration stops before committing,
and startup and overlapping replay refuse it, rather than issuing a second share.
Recovery is deliberately stricter: if RC.3
orphaned a matching record and cleared its proof hash, an empty share ledger
does not prove the weight was never paid. Keep the overlapping journal for
reconciliation. The lookup uses the existing pool/miner index; no extra
all-coin index on untagged shares is needed. Rerunning the migration removes
the superseded index from earlier development builds.

**If Beam shared settlement reports `inverted-round-order`:** the miners' recorded
timestamps and chain heights disagree. Verify both proofs on a synchronized node,
check sender clock offsets and reconcile journal arrivals. Keep the affected
wallet paused. A conclusively orphaned candidate can leave the pending set via
normal classification; a late winner after settlement is quarantined. Review
the consumed work, fees, balances and wallet history before releasing funds.
Never edit a timestamp to force the desired order. SOLO finder rewards do not
depend on shared round order.

**If settlement reports `journal-awaiting-import`:** a short-lived reservation
is normal during a submission. If it persists after all writers stop, preserve
the database, recovery files and their state directories. Check counts without
printing the private records:

```sql
SELECT poolid, count(*) FROM beam_journal_receipts GROUP BY poolid;
```

After stopping all origins and payout writers, collect the original journal
and any outcome records from each origin. Import those **before** recovering
inbox-only records: a local negative outcome rules out a reward even if the
wallet reports an exact proof match. If an origin or its journal cannot be
accounted for, leave settlement stopped. Do not clear the inbox with SQL.
A genuinely lost reply can proceed to wallet/explorer reconciliation after
the operator imports the exact inbox record with `-rs <source> --reconcile-lost-beam-replies`.
Ordinary imports, including replays, cannot clear an unresolved node-outcome
hold. For a previously imported source use a private copy with its original
basename. Use the override only for records you have verified have no retained
definitive outcome. Import uses a bounded lock per
Beam pool, not one set of advisory locks for every height in the file.

The same rules apply to retired-job candidates. A definitive rejection or a
post-reservation failure to send prevents both deferred share credit and the
block reward. An accepted late candidate still needs independent wallet and
explorer confirmation. A materialized current-job share awaiting its reply
does not hold a different SOLO finder at a different height. Shared schemes
still need chronological settlement; otherwise an earlier round could change
the allocation or consume the shares used by the later one.

**If settlement reports `conflicting-node-outcomes`:** the same immutable
claim has both a definitive acceptance and a definitive rejection. Settlement
stays stopped for that Beam pool, including on other payout hosts. Preserve the
database, journals and node evidence from all origins. Do not retry a send,
delete the claim, or use the lost-reply override to choose between the notes.
Use [report-beam-holds.sql](../scripts/ops/report-beam-holds.sql) with
`psql -X -v ON_ERROR_STOP=1 -f /absolute/path/to/scripts/ops/report-beam-holds.sql`
on the wallet's database, login and ledger search path. It counts blocking
claims, including stale decisions and round conflicts for registered Beam pools,
after verifying hold visibility and ledger
identity. An error is not an all-clear. A zero-row report means no Beam
outcome hold at that snapshot, not permission to send. For additional context:

```sql
SELECT poolid,count(*),sum(withheldweight) FROM public.beam_proof_claims
WHERE withheldweight IS NOT NULL GROUP BY poolid;
SELECT relname,n_live_tup AS estimated_rows,pg_size_pretty(pg_total_relation_size(relid)) AS storage
FROM pg_stat_user_tables WHERE schemaname='public' AND relname IN ('beam_proof_claims','beam_receipt_windows');
```

Changing schemes, restarting, or moving the payout writer does not release a
shared-history dispute. A pending or quarantined lower winner, a different
height recorded no later than the paid round, or an unbounded receipt can
hold admission. A journal receipt with a missing or invalidated observation
time is unbounded even at a known higher height. An already confirmed height
uses the separate proof and allocation checks, not a second round boundary.
A recorded SOLO allocation alone does not impose shared ordering. Beam SOLO
cleanup preserves all miners' contributions to unresolved lower effort windows,
including work between the preceding height and the disputed height.
On restore preserve the windows, receipts, blocks and decisions
together. Pause all payout writers, verify the real chain order and receipts
against the affected credits, fees and wallet batches, and independently
review the reconciliation before resuming. Do not delete disputed rows.

Keep the evidence for manual reconciliation; the importer never reverses
posted balances. Proof claims and per-height revision windows are durable
records, not a cache: monitor their storage and do not prune them by age.

A `premature-deferred-credit` alert means a tagged share exists before its recorded release.
Stop Beam writers, including remote payout writers; preserve the journal, database and wallet
history. On a restored copy, trace that exact pool and proof through the original receipt,
share window, balances and payment batches. If independent evidence proves the tagged rows
are premature and unspent, archive them and remove only those rows in a reviewed transaction.
Otherwise retain the hold. Rerun the hold report **and settlement check** before restarting;
a clear outcome report alone does not clear a premature-weight alert.

Every custodial Beam allocation, including ordinary SOLO rewards, records a per-height receipt
in the same transaction as the balance credit. The migration backfills confirmed blocks with
identifiable accepted or released Beam commitments. Untagged historical rows cannot be
attributed to Beam from their height alone: do not mix financial tables from different backups.
A pending or ready deferred marker with a missing or incompatible block type is a hold,
not an ordinary share. Verify the original proof and ledger before correcting the row.
A marked height must have exactly one confirmed block, and it must match the receipt.
A missing winner or a second confirmed block (even an identical copy) holds new wallet
batches and settlement after a partial restore. Restore consistent evidence or reconcile balances and wallet sends;
never delete the allocation marker, replay a send, or infer nonpayment from an empty share table.
Recovery manifest checks also require the manifest and shares to resolve to the same ledger.
Keep the original file and marker on failure; correct the recovery database and search path.

The first explicit rejection of an already released deferred proof also holds
future allocations, even without an earlier positive node reply. The hold
survives a missing or downgraded ledger claim and refuses **new wallet batches** for that pool on every host.
It cannot recall a batch admitted before the conflict. Stop all origins,
importers, exporters and payout writers. Preserve backups, both original
node responses, wallet and explorer records, the exact receipt and wallet batch history.
Reconcile any outstanding sends and posted balances independently; never replay a send.
If proof, recipient, or money movement remains uncertain, leave the hold in place.

For a single verified claim on the standard public schema, use the packaged
[resolve-beam-outcome.sql](../scripts/ops/resolve-beam-outcome.sql) as a database administrator, first on a restored
copy. Retain the reviewed evidence manifest and its SHA-256 in a private case file.
Use `psql -X -v ON_ERROR_STOP=1` on the intended database with the following transaction.
Replace every placeholder, including the script's absolute path. Review the dry run;
only after independent approval repeat the transaction with `COMMIT` instead of `ROLLBACK`.

For **every** decision, including an already bound or confirmed block, set
`beam_case.proof_hex` to the original 224-character physical proof and set
`beam_case.original_claim` inside the transaction to the exact compact UTF-8
JSON used by the recorder's claim digest: a Newtonsoft.Json array of miner,
source (including null), UTC .NET ticks divided by ten (integer microseconds
since year 1), network difficulty (double), and the original confirmation
marker. Use the original private receipt, not values guessed from a block.
The resolver checks its SHA-256, all five fields, the physical proof and a
target row. Identical unpaid quarantined copies are retired in the same
transaction; a competing attribution is not. A canonical confirmed header hash
alone cannot establish a binding; its stored commitment must match the receipt.
If evidence is unavailable, keep the hold in place.

Find the raw solution and nonce in the **original candidate's** private inbox
or recovery record. A matching Beam header's PoW also contains the packed
difficulty after the nonce: exclude those final eight hex characters. A
different winning header at the same height is not evidence for a rejected
candidate. Reconstruct the JSON from the original record (or unmodified block
attribution and original marker), retaining the recorder's types and spelling.
For an extant tagged share, its assigned `difficulty`, formatted with .NET
`ToString("R", CultureInfo.InvariantCulture)`, can supply `weight_text`;
do not substitute network or actual difficulty.

For every ordinary proof, whether its credit was posted first, withheld or
already consumed (including legacy binding), set `beam_case.weight_text` to the original assigned
weight in the recorder's invariant round-trip spelling (e.g. `2`, not
`2.0`). Neither the mutable withheld amount nor the block ID alone is evidence.
The resolver checks the commitments and re-reads the final block, tagged
shares, duplicate rows and claim after deferred constraints run. A mismatch
rolls back the repair and leaves remote wallet admission closed.
For deferred credit the original raw proof and marker must still match while
pending or ready; after confirmation the release digest must commit to that
same proof and weight. A changed finder or commitment reopens the hold.
No tagged deferred weight is allowed before release. After an accepted release,
only one correctly attributed share may remain, or none if it was consumed.
A rejected unconfirmed ordinary block must still be orphaned with zero reward;
this is distinct from a review of a block that was already confirmed.

The default public read policy on the protected holds table must remain
unfiltered. Startup and wallet admission refuse a missing unconditional read
policy or an extra restrictive SELECT/ALL policy. Review policy drift with the
independent database administrator rather than granting the wallet BYPASSRLS.

```sql
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL beam_case.database='EXPECTED_DATABASE';
SET LOCAL beam_case.pool='POOL_ID';
SET LOCAL beam_case.proof='EXACT_PROOF_KEY';
SET LOCAL beam_case.claim='EXACT_CLAIM_KEY';
SET LOCAL beam_case.block_id='BLOCK_ID';
SET LOCAL beam_case.proof_hex='ORIGINAL_SOLUTION_THEN_NONCE';
SET LOCAL beam_case.original_claim='EXACT_ORIGINAL_COMPACT_JSON';
-- Required for every ordinary proof:
-- SET LOCAL beam_case.weight_text='ORIGINAL_INVARIANT_WEIGHT';
SET LOCAL beam_case.case_id='CASE_UUID';
SET LOCAL beam_case.evidence_sha256='LOWERCASE_SHA256';
SET LOCAL beam_case.decision='accepted-or-rejected';
SET LOCAL beam_case.ledger_review='all origins, balances and wallet batches reconciled';
\i /absolute/path/scripts/ops/resolve-beam-outcome.sql
SELECT resolution,resolutionaudit FROM miningcore_beam_control.decisions
WHERE ledger='public' AND poolid=current_setting('beam_case.pool') AND proofkey=current_setting('beam_case.proof')
  AND claimkey=current_setting('beam_case.claim');
ROLLBACK;
```

Use exactly `accepted` or `rejected`. The command retains both original outcomes,
does not pay, reverse balances or alter confirmed blocks, and only releases an
exact, materialized claim. An accepted unsettled claim must pass normal maturity
checks again. A rejection orphans the unsettled block. Missing/ambiguous block
identity, competing claims and outstanding wallet batches require further
investigation, not a broader UPDATE. Verify the decision, remaining holds and
wallet state before restarting writers. Retained inbox rows with no materialization
evidence still require normal import of their original receipt.

Rejecting a previously released *deferred* proof removes only its tagged weight
from future windows. A valid *current-job* share earns ordinary credit even if
the node rejects the block. The resolver posts it only when the original import
recorded that it was withheld; absence of a share after pruning is not proof it
was never paid. A historical released block with a canonical hash but no proof
binding stops replay at that height even when the previous round consumed the
share. Reconcile from original evidence; never infer a binding from height alone.

A definitive node rejection never pays a deferred reward. If an earlier
maturity pass already observed an exact chain match, the second pass checks
again. A repeated positive match is reported as a financial/security alert
(`node-rejected`); the row is orphaned without allocating the reward. Preserve
the proof, both observations and wallet records for independent reconciliation.

Use [the recovery importer](#inspect-and-import-a-recovery-journal) first for
intact journals; successful receipt import clears the matching hold in the
same transaction. If the origin stopped after the inbox commit but before
creating a file, the `record` column retains the exact JSON line. On a
private filesystem, reconstruct only verified outstanding records from that
database backup using unaligned, tuples-only psql output (one `record` per
line, without JSON reformatting); use a separate recovery source, not a live
journal. Check pool IDs, source overlap and existing manifests before import,
especially for ordinary shares without a proof identity. Do not copy records
to public reports, resend a proof, delete a reservation, or edit balances to
clear the warning. Keep genuinely competing claims for reconciliation.

This guide expands the beginner database steps in the root README. Commands assume PostgreSQL is on
the local Linux host; adjust host names and access controls for a private database server.
Fresh-install and partitioning commands use the active prebuilt-release path under
`/opt/miningcore/migrations/`. Upgrade commands are the deliberate exception: they use the verified
candidate's immutable versioned directory so the old active release cannot supply stale SQL. A
source-build operator should substitute the checkout's
`src/Miningcore/Persistence/Postgres/Scripts/` directory while preserving each filename and the
documented migration order.

| Task | Section |
| --- | --- |
| Create a new database | [New installation](#new-installation) |
| Back up and prove a restore | [Back up and restore](#back-up-and-restore) |
| Upgrade an existing schema | [Upgrade an existing database](#upgrade-an-existing-database) |
| Recover a full filesystem or share journal | [Recover after disk exhaustion](#recover-after-disk-exhaustion) |
| Reconcile a fatal share-accounting incident | [Fatal share-recovery state](#reconcile-fatal-share-recovery-state) |
| Release a stale payout owner safely | [Payout-manager ownership](#recover-payout-manager-ownership-safely) |
| Inspect the live database | [Routine inspection](#routine-inspection) |
| Partition a large shares table | [Advanced partitioning](#advanced-share-table-partitioning) |

## New installation

### New database or existing database?

Use the schema files from the **release you actually selected**. The install
examples deliberately default to published stable v0.3.0; they do not silently
install a candidate. Select RC.4 explicitly only when its verified assets are available,
or use an immutable RC.4 source checkout.

| Database state | Correct path |
| --- | --- |
| RC.4 (fresh or existing) | Follow the [RC.4 migration matrix](upgrade-v0.4.0-rc.4.md#database-migration-matrix). Include ordinary reward policies, merged entitlements even on SOLO/SOLO, pooled route control and Beam storage as applicable. |
| RC.3 (fresh or existing) | Select the [RC.3 database path](upgrade-v0.4.0-rc.3.md#pick-the-right-database-path). A commissioned RC.2 database needs no new migration; restricted-role checks are separate. |
| RC.2 (fresh or existing) | Follow the [RC.2 database checklist](upgrade-v0.4.0-rc.2.md#database-preparation). Wallet control requires a separate administrator step, even after a fresh schema import. |
| New, empty database for RC.1 | Import that RC.1 release's `createdb.sql` once. It already includes the shared accounting/PPS arithmetic structures, direct-SOLO/payout/recovery structures and Pearl schema present in that release. Do not then replay the upgrade migrations. |
| Existing v0.3.0 or older database | Never rerun `createdb.sql`. Back up and follow the [release-specific migration matrix](upgrade-v0.4.0-rc.1.md#database-migration-matrix); apply only the required upgrade scripts. Unchanged, prepared BTC SOLO or LTC/DOGE SOLO/SOLO needs no new SQL solely for RC.1. |

The fresh schema keeps PPS arithmetic at version 0 unless the administrator
performs the separate activation procedure. Having tables does not enable Pearl,
install its optional worker bundle or configure a pool. Do not run ownership
upgrade preflights against an empty database before importing the fresh schema;
those checks deliberately require existing relations.

If setup/import stops, use [the operator troubleshooting guide](troubleshooting.md#when-an-rc1-upgrade-stops).
Do not delete an existing database or rerun the full schema to suppress an error.

### Create and initialise the database

Use a currently supported PostgreSQL release. PostgreSQL 15 or newer is a sensible baseline for a
new pool even if the schema remains technically compatible with older versions.
The PPS arithmetic schema contract is tested on PostgreSQL 15, 16, 17 and 18.
Validate a future PostgreSQL major with the same compatibility tests before upgrading.

```console
sudo -u postgres psql
```

```sql
CREATE ROLE miningcore WITH LOGIN ENCRYPTED PASSWORD 'CHANGE_ME_TO_A_STRONG_PASSWORD';
CREATE DATABASE miningcore OWNER miningcore;
\q
```

Import the complete current schema from the installed migrations:

```console
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  --single-transaction \
  -f /opt/miningcore/migrations/createdb.sql
```

For a source-only installation from the repository checkout, use the reviewed source schema
instead of the prebuilt `/opt/miningcore` path:

```console
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  --single-transaction -f - \
  < src/Miningcore/Persistence/Postgres/Scripts/createdb.sql
```

Run either command from the layout it documents, never both. `createdb.sql` is only for a new,
empty database. `-f -` makes `psql` read stdin as file input, so SQL errors include input line
numbers and `--single-transaction` follows the documented file-input form. The invoking shell opens
the redirected checkout file before `sudo` starts `psql`, so the `postgres` account does not need
permission to traverse the developer's home directory. Use the release upgrade procedure for an
existing database.

Confirm the application login works:

```console
psql -h 127.0.0.1 -U miningcore -d miningcore -c "SELECT current_user, current_database();"
```

### Optional next step for larger pools

Before starting Miningcore or importing shares, consider
[Advanced share-table partitioning](#advanced-share-table-partitioning). It is optional, but can
improve query and maintenance isolation for a large multipool deployment. Immediately after initial
schema creation is the simplest time to enable it because the `shares` table is still empty.

Small and single-pool installations can keep the standard table. Partitioning is not a requirement
for correctness, and the appendix must not be run automatically against a populated live database.

### Best-share dashboard data

The current `createdb.sql` already creates the storage and indexes used by the miner dashboard's
`bestShare` and `bestSessionShare` API fields. No separate best-share table or running aggregate is
required:

- `shares.actualdifficulty` stores the achieved difficulty used for the best-share comparison.
- `shares.sessionid` associates a share with the worker's logical mining session.
- `minerstats.sessionid` identifies the current sessions represented by the latest statistics sample.

Miningcore calculates lifetime Best Share as the maximum `actualdifficulty` for the miner. Best
Session Share is the maximum for the session IDs in the miner's current statistics sample. The same
values are calculated per worker. Because they are derived from retained share history, deleting or
archiving old share rows can reduce the reported lifetime Best Share.

Existing databases created from an older schema should verify these columns before deploying the
current binary. Do not rerun `createdb.sql` over an existing database.

Use `pg_hba.conf`, PostgreSQL TLS and a host firewall when Miningcore and PostgreSQL are on different
machines. Do not expose port 5432 to the internet.

## Back up and restore

Create a compressed logical backup before every schema change:

```console
sudo -u postgres pg_dump -Fc -d miningcore > miningcore-$(date +%F).dump
pg_restore --list miningcore-$(date +%F).dump > /dev/null
```

The local administrator form includes partitions and other objects created by an administrative
role even when the runtime `miningcore` role cannot lock those objects directly. For a remote
database, use a dedicated backup role with read and lock access to every schema object instead of a
superuser.

Restore into an empty database during a tested recovery exercise:

```console
createdb -h 127.0.0.1 -U postgres -O miningcore miningcore_restore_test
pg_restore -h 127.0.0.1 -U postgres -d miningcore_restore_test --exit-on-error miningcore-YYYY-MM-DD.dump
```

Provision the original application and administrator roles on the destination first, and preserve
ownership and ACLs. Do not use `--no-owner` or restore protected audit objects as the application
role. If administrator identities change, explicitly transfer protected objects to the intended
separate administrator before reapplying migrations; never give that role to the application.

A backup is not proven until it has been restored and checked. For guided payout recovery, complete
[the post-restore audit steps](#payout-recovery-after-a-logical-restore) in every backup drill.

## Upgrade an existing database

For revisions after RC.3, also follow [ordinary reward cutover](#ordinary-reward-cutover)
before switching binaries. The older version-specific instructions below are not sufficient.

For the v0.3.0-to-v0.4.0-rc.1 transition, first use the
[release-specific migration matrix](upgrade-v0.4.0-rc.1.md#database-migration-matrix).
An unchanged canonical Bitcoin SOLO or LTC/DOGE merged SOLO/SOLO deployment needs no new
SQL solely for this upgrade when its v0.3.0 prerequisites are already installed.
PPS and pooled merged accounting require the new arithmetic schema even when
arithmetic version 0 is retained. Pearl has additional opt-in tables.
An otherwise complete **v0.3.0 accounting schema → standalone
[`add_pps_arithmetic_version.sql`](pps-arithmetic-migration.md#explicit-one-way-activation)**,
not the cumulative sequence. Set `MININGCORE_CANDIDATE_DIR` to the exact verified
immutable candidate first; stop all writers and prove the backup as described below
before running either path. The standalone path additionally requires matching
non-superuser application ownership; follow the [ownership precondition and recovery choices](pps-arithmetic-migration.md#standalone-ownership-precondition).
Run the packaged read-only preflight before the migration; a failed check must
stop the sequence, not select a fallback automatically:

```console
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/scripts/release/check-pps-arithmetic-ownership.sql" &&
  sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
    -f "$MININGCORE_CANDIDATE_DIR/migrations/add_pps_arithmetic_version.sql"
```

The cumulative sequence below is **only for databases missing earlier prerequisites**
or an explicitly reviewed accounting-ownership repair,
including adding accounting to a database without it. Do not rerun it on a complete
v0.3.0 accounting schema, or merely because an already prepared SOLO service is being replaced.

The cumulative example below deliberately targets v0.4.0-rc.1, unlike the stable
installation defaults. Use it only after the candidate's assets are published.
For RC.2, replace the version assignment in that example with
`export MININGCORE_VERSION=v0.4.0-rc.2` and use the verified RC.2 archive:
its three prerequisite SQL scripts are unchanged. This manual sequence has no
version guard and is not a complete RC.2 cutover; continue with the
[RC.2 database steps](upgrade-v0.4.0-rc.2.md#database-preparation).
For a v0.2.x-to-v0.3.0 stable upgrade, follow the [v0.3.0 prerequisites](releases.md#v030-highlights)
and use SQL from the verified v0.3.0 archive, not this RC directory. The RC
accounting migration contains newer schema changes absent from v0.3.0.

> [!IMPORTANT]
> Payout-manager ownership was already required before v0.3.0; it is not a new RC.1 migration.
> A deployment missing that prerequisite must install it before starting any node with payment
> processing enabled, not only an LTC/DOGE node. Schedule a maintenance window for schema changes.

First extract and verify the selected candidate release without changing `/opt/miningcore`, following
the [release upgrade procedure](releases.md#upgrade-or-roll-back). Stop Miningcore block writers,
share-relay senders, receivers and recorders, recovery importers and payout managers on every node
that uses the database, take a verified backup, then point this shell at that exact immutable
candidate and apply the migrations with `ON_ERROR_STOP`:

```console
export MININGCORE_VERSION=v0.4.0-rc.1
export MININGCORE_UBUNTU=26.04 # use 22.04 with the compatibility archive
export MININGCORE_CANDIDATE_DIR="/opt/miningcore-${MININGCORE_VERSION}-linux-x64-ubuntu-${MININGCORE_UBUNTU}"
test -d "$MININGCORE_CANDIDATE_DIR/migrations" &&
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/scripts/release/check-share-owner.sql" &&
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/migrations/add_auxpow_block_idempotency.sql" &&
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/migrations/add_payout_manager_ownership.sql" &&
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/migrations/add_share_accounting.sql"
```

Choose the candidate directory that exactly matches the verified version and host target. Never run
upgrade migrations through the stable `/opt/miningcore` symlink: it must continue pointing to the
old release until every required candidate migration succeeds.
The initial read-only share-owner check requires no accounting tables and stops
this chain if `shares` is superuser-owned. It performs no ownership repair.
Use the [explicit ownership procedure](pps-arithmetic-migration.md#standalone-ownership-precondition)
before retrying rather than making the runtime a superuser.

The payout ownership migration assigns its tables to the database owner. The share-accounting
migration uses the existing `shares` table owner as the application role. Its cumulative
`add_share_accounting.sql` includes `add_pps_arithmetic_version.sql`, whose transition table
and guard/activation functions remain owned by the migration administrator. That boundary grants
the credit-table owner SELECT only, including when the database has a different owner.
Confirm the application role matches `persistence.postgres.user` and inspect the owners before
restarting Miningcore. See the [PPS arithmetic rollout](pps-arithmetic-migration.md) for activation:

```console
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore -c "
SELECT current_database() AS database,
       pg_get_userbyid(datdba) AS database_owner
FROM pg_database
WHERE datname = current_database();

SELECT schemaname, tablename, tableowner
FROM pg_tables
WHERE tablename IN (
  'share_recovery_imports',
  'payment_batches',
  'payout_manager_ownership',
  'share_accounting_groups',
  'share_accounting_prune_state',
  'pps_share_credits',
  'pps_credit_remainders',
  'pps_arithmetic_transitions'
)
ORDER BY schemaname, tablename;"
```

For payout/recovery tables, if the database owner is not the configured application role,
correct the ownership or grant that application role the required privileges before startup.
Keep `pps_arithmetic_transitions` and its functions owned by the administrator; runtime roles
need only SELECT on that table. Do not make the Miningcore runtime role a PostgreSQL superuser
or grant it permission to assume a superuser role. Membership that permits SET ROLE to a
superuser grants full administrative access even when the login itself is marked NOSUPERUSER.
For activation logins with narrower authority, follow the tested
[dedicated PPS boundary owner procedure](pps-arithmetic-migration.md#dedicated-non-superuser-boundary-owner)
after each migration; the schema migration itself still runs as the database administrator.

The payout ownership migration is required wherever payment processing is enabled and for recorder or
recovery-only deployments using the `-rs` importer. Verify the four
[candidate indexes](upgrade-v0.4.0-rc.4.md#provisioning-and-inherited-prerequisites)
for every merged route, direct BTC/BCH coinbase SOLO and every enabled PPS pool.
The direct outbox is separate. Only repair missing or incompatible indexes with
`add_auxpow_block_idempotency.sql` during the stopped-writer window.
Pooled LTC/DOGE merged mining and PPS also require share accounting. A PPS
share-relay sender relays ordinary accounting evidence but still persists accepted block
candidates synchronously and owns an emergency candidate journal. Share accounting is not required
by an unchanged SOLO/SOLO topology. Every existing merged deployment upgrading past RC.3,
including SOLO/SOLO, must apply `add_merged_solo_entitlement.sql` with writers stopped.
It does not backfill unknown historical entitlements from today's configuration.
For all merged routes follow the [ordered cutover](upgrade-v0.4.0-rc.4.md#ordered-cutover)
and [read-only inventory](merged-mining-litecoin-dogecoin.md#pooled-round-cutover).
For merged PROP/PPLNS, during the final stopped-writer migration window also apply
`add_merged_winning_share.sql` and follow the [pooled round cutover](merged-mining-litecoin-dogecoin.md#pooled-round-cutover).
All scripts stop instead of guessing when incompatible or duplicate state
requires manual review. Recovery mode validates the `share_recovery_imports` table, its required columns and its
immediate `filehash` primary key before scanning the journal, so a missing or stale migration fails
early with an actionable message.

During offline import (`-rs`), retirement holds a PostgreSQL `FOR SHARE` lock on the matching
manifest row until the final filesystem marker is removed. If you use a grant-only **offline
import role**, verify that it has `SELECT`, `INSERT` and at least column-level `UPDATE(created)`
on the original schema's `share_recovery_imports` table. The usual table owner already qualifies.
The importer does not update the timestamp; PostgreSQL requires an update privilege for the
row lock. Do not grant table-wide update/delete or change wallet-operator privileges for this.
The manifest must be a plain table with no inheritance parents or children. Before importing,
the offline role must pass a real `LOCK TABLE shares IN SHARE UPDATE EXCLUSIVE MODE`
check. Both import and retirement take this recursive lock, including for a plain table:
it prevents new inheritance children or partitions from changing the rows visible during
recovery. An owner qualifies; for a grant-only offline role, table-level `UPDATE`, `DELETE`
or `TRUNCATE` qualifies, as does `MAINTAIN` on PostgreSQL 17+. `SELECT` and `INSERT` alone
do not. Use a dedicated offline role; do not broaden miner-facing or wallet permissions.
Complete recovery before partition maintenance. If the partition tree changed after commit,
keep the source and marker and verify the original leaves and rows before resuming.
Recovery queues behind short maintenance for up to five seconds per lock (less if the
session has a shorter lock timeout). On timeout, leave the journal and marker in place
and check maintenance before retrying. If `deadlock_timeout` is at least as long as
the lock wait, do not rely on ordinary autovacuum yielding before the timeout.
Legacy Beam imports, including files matched to an existing reservation, bind the
receipt inbox, gate and revision windows as well as the ordinary financial scope.
If any bound table was replaced, retain the evidence, restore the original tables
or follow the explicit reconciliation procedure. Root-only
legacy journals also bind the destination partition layout; PPS liabilities bind the
financial tables even on a plain shares ledger. Candidates also bind the blocks table;
identified non-PPS shares bind their accounting receipts. An older under-bound marker requires
explicit reconciliation, not deletion or blind replay.

The direct-SOLO migration is required before running a canonical Bitcoin `SOLO` pool under
`v0.3.0`, where `soloCoinbasePayout` defaults to `true`. An operator retaining the older custodial
flow may instead set `soloCoinbasePayout: false` before upgrading. The migration adds immutable
settlement evidence to `blocks`; historical rows remain null and continue through their original
custodial lifecycle. Startup checks the exact types and validated settlement/submission constraint,
dedicated candidate index, ordered reconciliation index, prepared-submission replay index and
statement-scoped update guards before direct work begins. The same row is a durable submission
outbox containing the exact serialized block; `prepared` and
`submitted-uncertain` entries are replayed idempotently rather than inferred from audit metadata.
See the [Bitcoin direct-SOLO guide](bitcoin-direct-solo.md#database-migration).

`add_share_accounting.sql` is additive and transactional. Do not attempt a live rollback by dropping
its tables or columns: they can contain PPS liabilities and replay evidence that are not reconstructible
from blocks. To roll back the application, stop every writer and payout manager, preserve the current
database, and restore the verified pre-migration backup into an isolated replacement database. Reconcile
balances and any payments created after that backup before directing miners or wallets to the older
version.

The migration also seeds the required `share_accounting_prune_state` singleton and recreates the
composite `(created, accountingid)` pruning index. Startup requires that index to be a two-key,
ascending B-tree with the standard `timestamptz` and UUID operator classes; a same-named BRIN,
descending, expression, partial or covering index is not an equivalent contract. It also verifies
the singleton row before accepting pooled/PPS financial work. Reapplying the migration repairs a
missing singleton or stale same-named pruning index while Miningcore is stopped. Reapplication drops
and rebuilds this index, so on a large accounting table allow enough maintenance time for the rebuild
instead of rerunning the migration speculatively during a short service window.

The migration also adds a database check requiring accounting ID, role and reward basis to be
either all absent or all valid, plus a foreign key from each identified share to its durable group
manifest. This protects the pair even if a custom writer bypasses Miningcore's application checks.

Merged-mining startup verifies its partial unique indexes. Payout processing uses PostgreSQL ownership
and an idempotent payment ledger. Only a clean shutdown clears the durable owner token. After a crash:

1. Prove the previous process is no longer running.
2. Reconcile wallet history for a payout that may have been submitted before its response was lost.
3. Follow the [guarded ownership recovery procedure](#recover-payout-manager-ownership-safely) only
   after that reconciliation.
4. Start exactly one payout manager for the pool/database set.

Automatic hot-standby payout takeover is intentionally unsupported.

## Recover after disk exhaustion

A full filesystem can stop PostgreSQL and coin daemons before Miningcore itself fails. Miningcore
may then show PostgreSQL connection refusals, daemon RPC errors and systemd restart throttling. Treat
those as downstream symptoms: restore storage and dependencies before restarting the pool.

First stop the restart loop and prove which filesystem is full. Check inodes as well as bytes, and
inspect the filesystems that actually contain PostgreSQL data, daemon data and Miningcore logs rather
than assuming they all reside under `/home`:

```console
sudo systemctl stop miningcore
sudo systemctl reset-failed miningcore
pgrep -af 'Miningcore|Miningcore.dll' || true

df -hT
df -i
findmnt -T /var/lib/postgresql
sudo du -xhd1 /var /home 2>/dev/null | sort -h
sudo journalctl --disk-usage
sudo lsof +L1
```

Free space only by removing or moving data whose purpose and recovery consequences are understood.
Do not delete `postmaster.pid`, PostgreSQL WAL files or anything under `/var/lib/postgresql` merely
to reclaim space. An open deleted file shown by `lsof +L1` continues consuming space until its owning
process closes it; investigate that service rather than deleting unrelated database files. Confirm
the affected filesystem now has both free blocks and free inodes before continuing.

Recover PostgreSQL before Miningcore. Ubuntu installations can expose both the umbrella service and
a versioned cluster, so inspect the actual cluster name before choosing a start command:

```console
pg_lsclusters
sudo systemctl status postgresql --no-pager -l
sudo systemctl start postgresql

# If the cluster remains down, substitute the values shown by pg_lsclusters.
sudo pg_ctlcluster REPLACE_WITH_VERSION REPLACE_WITH_CLUSTER start

pg_isready -h 127.0.0.1 -p 5432
psql -h 127.0.0.1 -U REPLACE_WITH_MININGCORE_ROLE \
  -d REPLACE_WITH_DATABASE -c "SELECT now();"
```

If PostgreSQL still fails, read the service and kernel evidence before changing its data directory:

```console
sudo journalctl -u postgresql -u 'postgresql@*' -b --no-pager -n 200
findmnt -no TARGET,SOURCE,FSTYPE,OPTIONS -T /var/lib/postgresql
sudo journalctl -k -b --no-pager -n 200
```

Stop and investigate filesystem or hardware errors when the mount is read-only or the kernel reports
I/O faults. Restore from a verified backup if PostgreSQL reports unrecoverable corruption; do not
attempt speculative WAL or control-file deletion.

Next recover every daemon required by the enabled pools and verify its RPC readiness. A daemon can
accept a process start while still returning an initial-sync or loading-state RPC error, so wait for
its normal blockchain-information call to succeed before starting Miningcore. Use the service names,
CLI clients, RPC ports and authentication from the deployment rather than copying a coin-specific
example blindly.

### Inspect and import a recovery journal

If the incident produced `Share Recorder Policy Fallback`, `Fatal share-recovery fallback failure`
or recovery-journal errors, reconcile the journal before restarting Miningcore. Use the absolute
journal path reported when the Share Recorder came online.

A normal fallback email proves only that its batch was force-flushed. It does not prove every earlier
batch succeeded or reveal shares that reached neither durable target. Review the complete outage
window for successful and fatal fallback messages.

A dual-target failure exits with status 74 and creates a hashed fatal latch below the service state
directory. The fatal log and alert give its exact path. The supplied systemd unit does not restart
status 74, and normal startup remains blocked while the latch exists or cannot be read safely.

#### 1. Stop and preserve the source

Stop Miningcore before inspecting or importing an active journal. Record its metadata and checksum,
then copy the original as incident evidence:

```console
sudo systemctl stop miningcore
sudo stat -- REPLACE_WITH_ABSOLUTE_RECOVERY_FILE
sudo sha256sum -- REPLACE_WITH_ABSOLUTE_RECOVERY_FILE
sudo cp --preserve=all -- REPLACE_WITH_ABSOLUTE_RECOVERY_FILE \
  REPLACE_WITH_EVIDENCE_COPY
```

#### 2. Review damaged records

Do not edit, truncate or import a corrupt original in place. Treat any of the following as possible
partial-write or replay evidence:

- a missing final newline;
- invalid JSON;
- a sequence, previous-frame link, count or hash mismatch; or
- a nested, unclosed or otherwise malformed frame.

Older unframed journals prove only their final newline boundary, not that the last multi-record batch
was complete. Retain the original and create a separate input containing only complete,
operator-reviewed records. Do not guess missing fields or add braces merely to make a fragment parse.

Ordinary share loss can affect proportional and PPLNS reward accounting. Do not dismiss an incomplete
record merely because it is not a block candidate.

#### 3. Run the one-shot importer

Use the reviewed source only after PostgreSQL is healthy:

```console
cd REPLACE_WITH_MININGCORE_INSTALL_DIRECTORY
./Miningcore -c /etc/miningcore/config.json \
  -rs REPLACE_WITH_REVIEWED_RECOVERY_FILE
```

The one-shot importer validates only configuration it consumes. At cluster level that allowlist is
`logging`, `persistence`, `pools`, `shareRecoveryFile`, `shareRecoveryStateDirectory` and optional
`coinTemplates`; malformed or duplicate live-only top-level settings are discarded while the file
is streamed. Recovery retains only the consumed `logging.level` and
`logging.enableConsoleColors` settings and validates their types; stale file-only logging settings
are discarded. An absent, null or wholly malformed logging section is replaced with default
informational, non-coloured console logging so emergency progress remains visible. Recovery returns
after its ownership and PostgreSQL preflights and does not initialize mining, hashing or native
solver runtimes.

Keep a non-empty `pools` array with unique, non-empty pool IDs and configure a complete
`persistence.postgres` endpoint for the target database. Pools may all remain disabled during the
import. Prefer the minimal set of pool IDs actually present in the reviewed journal: partition
preflight checks every configured ID, including an extra historical pool that has no record in this
source. Configured pool IDs are an explicit import allowlist: every journal record must match one
exactly. An unknown or mistyped record ID fails before a pending marker, transaction or manifest is
created. Add an intentional historical pool ID to the recovery configuration only after inspecting
the retained journal.

After a committed import, crash-resume retirement revalidates the marker,
manifest, record count and content hash without requiring those historical IDs to remain in the
current configuration; it cannot replay the already-committed data. Committed cleanup likewise
does not require current AuxPoW indexes because it never replays a block. In a mixed journal,
an outstanding matching Beam reservation is reconciled on the original ledger without reimporting
unrelated blocks or shares. If a reserved candidate lacks its own Beam attribution, supply the
original Beam pool ID and template rather than clearing its hold. An empty inbox for the journal's pools skips the preliminary scan;
both fresh imports and committed resumes lock intake for the journal's pool IDs in the same
order as multi-pool journal writers. A manifest-proven resume checks those pools once under
the locks: no reservations means no per-batch digest queries. If reservations exist it still
checks the exact digests on that transaction. An inbox hidden by row security
is not an empty inbox. Keep origins stopped until retirement: a reservation after commit is
new work, not part of the finished import. Fresh or unproven AuxPoW
imports still require those indexes before Miningcore publishes a pending marker or opens the
import transaction.

The configured recovery path and state directory still identify active journal
ownership, terminal anchors and interrupted retirement markers, even when `-rs` names a reviewed
copy.

Live mining settings do not need to be repaired before an emergency import. After ambiguity checks,
recovery rebuilds inactive pools from required `id` and optional string `coin` metadata.
A separate [reward projection](#ordinary-reward-cutover) checks the original address, recipients,
payment settings and merged route for new custodial block imports before any records are applied.
It does not enable wallet, daemon or listener settings. Normal startup restores strict validation for live configuration, so correct it
before restarting the pool.

Recovery checks a partition for every configured pool ID even though all sanitized pools are
disabled. Once the complete journal has passed integrity and semantic validation, Miningcore also
requires `add_auxpow_block_idempotency.sql` when an unpersisted block candidate uses
`bitcoin-direct`, `bitcoin-coinbase-direct`, `auxpow`, `auxpow-claim`, `merged-parent`, or `merged-parent-uncertain`. That requirement comes from the
recovery evidence itself rather than discarded live merged-mining settings, and it is checked before
the import transaction begins.

Coin definitions are required to classify new custodial candidates. Recovery retains valid
custom template paths and attempts to load and assign templates to every configured pool, including
disabled pools. A missing or malformed path, missing coin metadata, or undefined coin logs a warning
and share-only import continues. Stop and restore original metadata if a candidate cannot be
classified or its terms verified. Already committed retirement does not reinterpret rewards.
Database persistence and journal integrity failures remain fatal.

#### What the importer verifies

Before opening its PostgreSQL transaction, the importer validates:

- every versioned frame's markers, sequence and previous-frame link;
- the declared record count, record SHA-256 and deterministic frame digest;
- the complete terminal anchor when importing the configured chained-v2 recovery journal;
- the source's stable regular-file identity; and
- every record's pool ID against the configured recovery pool allowlist.

Frame hashes normalise line endings to `\n`, so they protect logical records rather than the original
physical newline encoding. Verified frame-comment lines are skipped while records are deserialized.

The importer then commits the records and their `share_recovery_imports` manifest atomically. Its
durable source-retirement marker advances through these phases:

1. `Committed`
2. `ArchiveDurable`
3. `AnchorRetirementAuthorised`
4. `AnchorRetired`

The source is atomically renamed with an `.imported-*` suffix and its directory is synchronized.
The terminal anchor is retired only after durable authorization, and the marker is removed and
synchronized last. Normal startup and fallback appends remain blocked while that marker exists.

#### Resume an interrupted retirement

If recovery reports an archive, directory-sync or anchor-retirement failure:

1. Do not edit, replace or grow the source.
2. Rerun the same recovery command with the same configuration and exact source path.
3. Retain the source, marker and terminal anchor if Miningcore reports changed or unavailable proof.

Before a committed marker can retire the source or anchor, Miningcore uses a fresh PostgreSQL
connection to confirm the exact manifest hash, filename and record count. It then revalidates the
complete chain, terminal anchor, semantic hash, record count and file identity. This allows retirement
to resume without inserting committed records again.

#### Path and overlap safety

- Symlink and hard-link aliases of the configured journal are rejected.
- A stable parent-directory symlink is supported, but later retargeting fails closed.
- Final-component symlinks, FIFOs and other non-regular sources are rejected before database access.
- Retain the imported archive and confirm its manifest row and record count.
- Reconcile the origin and existing manifest of journals from old working directories or deployments.

Manifests identify complete semantic files, not individual shares. Importing `A` and later importing
an overlapping `A+B` source can duplicate `A`; never combine or import overlapping recovery sets.

### Reconcile fatal share-recovery state

An `Uncertain PostgreSQL share commit` incident is deliberately different from an ordinary recovery
journal. Miningcore cannot prove whether PostgreSQL committed, so it does **not** append those shares
to the importable journal.

The status-74 latch names an exact-share sidecar and its expected SHA-256. The sidecar contains one
`shareJsonBase64=` record per line for read-only reconciliation. Verify its hash, decode the records
and compare them with PostgreSQL. Do not copy them into a journal or replay them unless reconciliation
proves they are absent.

A `detailState=hash-pending` latch remains authoritative even if its sidecar is absent or partial.
Earlier v2 incidents may call the equivalent state `incomplete`. Preserve the fixed latch, every
immutable `.incident` file, every sidecar and temporary evidence until each record has a conclusive
disposition.

#### 1. Verify the evidence read-only

Use the same configuration as the service so Miningcore resolves the correct journal and state
directory:

```console
cd REPLACE_WITH_MININGCORE_INSTALL_DIRECTORY
./Miningcore -c /etc/miningcore/config.json --verify-share-recovery-state
echo "exit=$?"
```

The verifier checks:

- every path-scoped incident's metadata, sequence and previous-digest chain;
- the fixed latch's expected incident count and chain tip;
- each sidecar's SHA-256 and decoded record count; and
- stable file identity and length while the restrictive no-follow handle remains open.

Sidecar records are limited to 1,048,576 characters. The smaller `.fatal`, `.incident` and
`.acknowledged` files use strict UTF-8, a cumulative 64-KiB raw-byte limit and a 16-KiB per-line limit.
Concurrent modification, path replacement, malformed data and memory exhaustion all fail
verification instead of being ignored.

The command returns status 74 when evidence is missing, malformed, hash-pending or incomplete. A
completed verified sidecar whose latch still records the immediately preceding hash-pending state is
the one recoverable transition; startup or acknowledgement completes that transition under the
mutation lock but still requires operator reconciliation.

> [!IMPORTANT]
> Successful verification proves only that the evidence is structurally complete. It does not prove
> the uncertain shares were reconciled against PostgreSQL. The verifier never edits, imports or
> deletes recovery files.

#### 2. Preserve the journal frame chain and terminal anchor

Recovery-journal frame chains detect duplicated, missing and reordered middle frames. Fatal
incidents use the separate sequence and previous-digest chain verified in the preceding step. New
journal writes also store their final sequence and digest under
`shareRecoveryStateDirectory/share-recovery-terminal`. Preserve this anchor with the journal during
inspection, backup and restore; startup and import reject a shorter otherwise-valid prefix.

Legacy/v1 history cannot gain retroactive protection. Retain the checksum captured before repair or
import and compare it with backups or monitoring when earlier truncation is plausible. Miningcore
must successfully enumerate the exact state directory before treating a marker as absent. A
directory, symlink, malformed or inaccessible marker remains unreconciled and blocks startup with
status 74.

#### 3. Remove a corrupt journal from the live path

If the configured active journal is corrupt and a separate reviewed copy was imported, preserve the
original evidence but remove it from the live journal path before clearing the latch. Prefer an
atomic rename on the same filesystem, recording the before/after path and checksum. Alternatively,
move it to a protected evidence directory on that filesystem or configure `shareRecoveryFile` to a
fresh empty path. Never replace the live path with repaired content silently:

```console
sudo sha256sum -- REPLACE_WITH_ABSOLUTE_RECOVERY_FILE
sudo mv -- REPLACE_WITH_ABSOLUTE_RECOVERY_FILE \
  REPLACE_WITH_ABSOLUTE_RECOVERY_FILE.corrupt-evidence-YYYYMMDDTHHMMSSZ
sudo sha256sum -- \
  REPLACE_WITH_ABSOLUTE_RECOVERY_FILE.corrupt-evidence-YYYYMMDDTHHMMSSZ
```

#### 4. Acknowledge only after reconciliation

Continue only after all of these are complete:

- the reviewed import and its manifest/count are verified;
- the corrupt active path has a recorded disposition; and
- every uncertain sidecar record has been reconciled against PostgreSQL.

Use the same configuration as the service. Do not manually delete the latch, incident metadata,
sidecars or journal evidence:

```console
cd REPLACE_WITH_MININGCORE_INSTALL_DIRECTORY
./Miningcore -c /etc/miningcore/config.json --verify-share-recovery-state
echo "verify_exit=$?"
./Miningcore -c /etc/miningcore/config.json --acknowledge-share-recovery-state
echo "acknowledge_exit=$?"
```

Both commands return status 74 when evidence is incomplete or unsafe. Acknowledgement:

1. repeats structural verification;
2. force-durably publishes an immutable `.acknowledged` anchor for the retained chain;
3. removes the active `.fatal` latch; and
4. synchronizes the state directory.

This process is idempotent if interrupted. It does not delete evidence or perform database
reconciliation for the operator. Startup accepts the acknowledged chain only while its latest anchor
covers every retained incident and every referenced sidecar still passes complete hash, framing and
record-count validation. Later incidents extend from that tip and require another reconciliation and
acknowledgement.

#### Legacy evidence and recovery locks

Prerelease v2-only sets use a v4 legacy-set anchor that preserves the original evidence. Do not rename
or rewrite those files.

Startup inspection, incident publication and acknowledgement share a cross-process `.mutation.lock`
in the recovery-state directory. Leave it in place. If Miningcore or another recovery command owns
the lock, stop the competing process or wait; never bypass the lock or edit the state by hand.

### Restart and verify

Finally start Miningcore and inspect its complete startup, API health and pool state:

```console
sudo systemctl reset-failed miningcore
sudo systemctl start miningcore
sudo systemctl status miningcore --no-pager -l
sudo journalctl -u miningcore -b --no-pager -n 200
```

If the database session disappeared during the outage, the durable payout-manager ownership marker
may correctly remain set even though PostgreSQL is healthy again. Do not clear it merely to make the
service start. Reconcile any possibly submitted wallet transaction, prove the old process is dead,
then follow [Recover payout-manager ownership safely](#recover-payout-manager-ownership-safely).

After recovery, verify a fresh PostgreSQL backup, retain the incident logs, and add monitoring for
filesystem bytes, inodes, the configured recovery-journal filesystem, PostgreSQL readiness, daemon
RPC readiness and the Miningcore service.
Miningcore's [native file rotation](configuration.md#log-files-and-rotation) bounds its own configured
file targets, but database, daemon, journal and reverse-proxy storage still require separate policy.

## Recover payout-manager ownership safely

Miningcore holds both a PostgreSQL session advisory lock and one durable ownership row for the
complete payout-manager lifetime. The advisory lock rejects a second live manager. The durable row
continues to block replacement after a process, host or database-session loss, because an operator
may need to reconcile a wallet submission whose response was lost.

### Guided payout ownership recovery

In a foreground terminal, normal startup can offer recovery before any hosted services start.
Use `--no-payout-recovery-prompt` for unattended terminals, containers with an allocated TTY,
or scripted tmux/screen sessions. This disables the prompt, not payout ownership protection.
Each prompt has a **two-minute idle timeout**, renewed after each answer. An active operator can
complete a longer standalone session; database operations remain bounded and cancellable.
If reconciliation needs longer than an idle interval, keep protection and rerun after completing it.

A retained owner without a live lock exits with status **78**; the packaged unit prevents restart
loops for this case. A live lock exits with retryable status **1**, so a short overlap does not
permanently stop a supervised service. Inspection reads lock state without acquiring the payout
lock. Successful foreground recovery continues startup, which must acquire fresh ownership.
Redirected input cannot approve release, and a non-terminal service never waits for input.

Before using guided release, install its audit storage and payment-history index. Stop all payout
managers and apply the migration from the verified candidate release **as a separate database
administrator**, in the same schema as `payout_manager_ownership` and `payment_batches`:

```console
sudo systemctl stop miningcore
sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore \
  -f "$MININGCORE_CANDIDATE_DIR/migrations/add_payout_recovery_audit.sql"
```

Use the candidate-directory selection and schema precautions in the upgrade procedure above.
The migration leaves retained owners and payment records unchanged. It creates an index on the
history ordering columns and an administrator-owned schema named `miningcore_audit_<ownership-OID>`.
The assistant displays its exact name. This schema contains `payout_manager_recovery_events` and
its append function; the application receives schema USAGE, table SELECT and function EXECUTE,
with no direct INSERT, UPDATE, DELETE, TRUNCATE or schema CREATE. Fresh `createdb.sql` includes it.
The separate schema protects history even when `miningcore` owns the database and therefore owns
`public` through `pg_database_owner` (PostgreSQL 15+).

#### Managed PostgreSQL without a superuser

Use a separate non-superuser migration administrator (for example `dbadmin`) on RDS,
Cloud SQL or similar services. The first migration statement creates an index on the
application-owned `payment_batches`, so database `CREATE` alone is insufficient. A role
administrator with the necessary grant authority must grant the migration administrator
inherited membership in the application owner, **never the reverse direction**:

<!-- BEGIN MANAGED RECOVERY GRANTS -->
```sql
GRANT miningcore TO dbadmin WITH INHERIT TRUE; -- PostgreSQL 16+
GRANT CREATE ON DATABASE miningcore TO dbadmin;
```
<!-- END MANAGED RECOVERY GRANTS -->

For PostgreSQL 15, use `GRANT miningcore TO dbadmin` and ensure `dbadmin` has the
`INHERIT` role attribute. Provider administrators still need authority to grant these
privileges; `CREATEROLE` alone does not imply every grant is permitted. Connect directly
as the migration administrator with `USAGE` on the ownership schema. Initial index creation
also needs `CREATE` on that schema; the default database-owning application role already has
it on `public`. For a custom schema, arrange that privilege explicitly during installation
and revoke any temporary direct grant after migration. Connect
as `dbadmin`, retain the ownership schema's search path, and run the same migration with
`ON_ERROR_STOP=1`. Do not switch the session to `miningcore`: the migration resets `ROLE`
and uses `session_user` as the protected audit owner. Keep that separate owner for future
migration reruns. The application must never inherit or be able to assume `dbadmin`.

After success, revoke membership and database `CREATE` if they were granted solely for
this migration (`REVOKE miningcore FROM dbadmin` and
`REVOKE CREATE ON DATABASE miningcore FROM dbadmin`). Preserve any pre-existing grants
needed for administration. Confirm that the audit schema/table/function remain owned by
`dbadmin`, the application cannot drop that schema, and reapply and verify the
[dedicated recovery permissions](#dedicated-recovery-identity-and-permissions).
Later reruns by that same audit owner do not require those temporary grants when the
history index and protected audit schema already exist. The migration validates the existing
index's complete required shape without recreating it. A missing index, a new ownership schema
or a restore that needs new audit storage requires the temporary grants again; an incompatible
index still stops migration for administrator inspection. Revoke newly temporary grants after
successful repair and reapply the dedicated recovery permissions after every rerun.
PostgreSQL documents [role inheritance and membership](https://www.postgresql.org/docs/16/role-membership.html)
and the [grant options](https://www.postgresql.org/docs/16/sql-grant.html).

#### Running the assistant

Reapplying the migration moves an earlier ownership-schema audit table into the protected schema
without changing its event UUIDs. If both locations contain audit tables, it stops for administrator
reconciliation. It also rejects an incompatible existing history index instead of silently accepting
it. Inspect any reported index mismatch before replacing the index with
`CREATE INDEX idx_payment_batches_recovery_created ON payment_batches(created DESC, poolid, transactionconfirmationdata)`
in the ownership schema during the maintenance window. Do not drop payment or audit data.
Without this migration, normal clean startup remains available, but guided release fails closed.

With the default application-role permissions, run the standalone assistant as the service account,
with the same configuration/environment. For dedicated credentials, use the separate identity in
[the dedicated recovery example](#dedicated-recovery-identity-and-permissions) instead:

```console
sudo -u miningcore /usr/bin/dotnet /opt/miningcore/Miningcore.dll \
  -c /etc/miningcore/config.json --recover-payout-ownership
```

It starts no mining, API or wallet services and exits after recovery. Substitute the actual paths
for custom layouts. Preserve PostgreSQL environment settings (such as `PGSSLROOTCERT`) and
certificate access. Do not change database roles to bypass a permission failure.
Standalone recovery requires the same patched runtime as the service: .NET and ASP.NET Core
10.0.16 or later in .NET 10, with the release's reviewed PKCS dependency. On Linux, if
the selected host only has 10.0.15, it reports a missing framework and exits **150** before
Miningcore starts. If Miningcore starts and its managed dependency guard rejects the installation,
recovery exits **78** before connecting to PostgreSQL. The packaged service suppresses retries
for both statuses. Repair the service host, run the [preflight from the staged archive or Ubuntu
source build](dependency-security.md#deployment-when-distribution-packages-lag), then retry with
that same host. The read-only share-recovery verification command can warn and continue only
when the .NET host can start it.

The assistant displays the database, role, endpoint, ownership schema/relation identity, previous
host/PID, acquisition time and owner token/generation. Option **2** refreshes these details and
payment evidence; option **3** refreshes again before asking for confirmations. A changed owner,
database identity or live lock refuses release. The resolved payment table's schema/OID is shown;
a table outside the ownership schema is not used as evidence. If available history was displayed,
release pins and rechecks that relation too; replacement or a changed resolution refuses release.
This does not freeze the contents between prompts: reconciliation must still include external wallets/logs.

Payment history is optional; each query is bounded to two seconds and returns the latest ten batches
across all times. Each row is labelled before or at/after acquisition (or acquisition unknown).
It is skipped entirely while a live payout lock exists. A missing/denied/timed-out query is labelled
unavailable, not presented as an empty payment history. These rows are not a complete wallet
history and cannot prove an old process is dead or that no unrecorded payment was sent. Reconcile
wallets, logs and database records externally whenever evidence is incomplete.

Choose **1** (default) to keep protection. Release requires `STOPPED`, `CHECKED`, a nonempty
incident reference (up to 200 characters; do not include secrets), and `RELEASE <owner-token>`.
Surrounding whitespace is ignored. Blank input, EOF, failed confirmation, cancellation or timeout
before release keeps protection. Release refusals return 78. Inspection/connectivity errors return
1 and explicitly say whether a release was attempted.
Inspection checks the login's audit append access before offering release. A restricted login is
directed to the dedicated recovery identity and keeps protection without asking for confirmations.
The check repeats on refresh; permissions and all ownership safeguards still apply at release time.

Terminal detection and confirmation strings are procedural checks, not authentication. Software
controlling a pseudo-terminal can supply the same answers. Restrict access to the host and database
credentials; use the dedicated recovery login described below when stronger separation is required.

Release reacquires the advisory lock and checks the exact token/generation, database/role/endpoint
and pinned ownership table. It inserts the complete previous owner, release time, releasing host/PID
and incident reference through the protected append function into the audit table **in the same transaction** as clearing
ownership. Audit insertion failure rolls the release back. The terminal reports the audit event UUID;
standalone mode and the normal foreground recovery prompt always send warning-level recovery audit events to the console, even with
`error`, `fatal` or `off` configured for ordinary service logging. Both disable service log-file
targets during recovery. Foreground startup restores the configured service logging after the
assistant returns or fails. Balances, payments, batches and generation are unchanged.

**The protected database audit receipt is the durable recovery record.** A release through the
foreground startup prompt is not written to `miningcore.log`, API logs or per-pool log files,
even when their configured level would normally accept the warning. Central collection of those
files alone therefore does not capture recovery releases. Preserve the terminal receipt (or its
captured console/journal entry) in the incident record and include the protected audit rows in
your central audit-retention and backup procedures. A missing service-log line does not mean
ownership was not released; verify the displayed receipt UUID against the audit table.

Audit rows survive later lease acquisition. UPDATE, DELETE and TRUNCATE are rejected, and the
application role is not granted those privileges and cannot drop the administrator-owned audit
schema or table. The database owner can still drop the entire database, and a superuser can alter
any object. The append function accepts typed evidence and records the database and calling role
itself, without running privileged SQL against application-owned relations. It also requires the
calling backend to hold the exclusive payout advisory lock in this database. This prevents unlocked
append calls, but an authorised caller that acquires that lock can still supply false incident/owner
claims. It is an operational
record of authorised recovery, not independent proof against compromised financial credentials.
For stricter separation, an administrator can revoke the application's EXECUTE grant and grant it
only to a dedicated recovery login with the necessary ownership-table access; use that login's
configuration for standalone recovery. Normal startup can still inspect ownership, but cannot
release it without the recovery login. Never grant the application membership in the audit owner.
Keep recovery credentials outside the service account's readable configuration and secret stores.
Verify effective permissions with both logins, including inherited role grants, after each migration
or restore: the application must lack append-function EXECUTE and the recovery login must retain it.
This separates access to audited recovery; it does not remove the database owner's ability to alter
application-owned tables or make operator confirmations independent evidence of wallet reconciliation.

Retain the release receipt UUID, UTC time and incident reference in central operational logs and
the incident ticket. The release logger records all three, with the reference escaped; do not put
secrets in it. Back up the whole database, including every `miningcore_audit_*` schema and its ACLs;
a public-only dump omits the history. Verify restoration and permissions during backup drills.
When an ownership table is deliberately replaced, preserve its old audit schema for retention;
its successor has a different OID and audit schema.

### Dedicated recovery identity and permissions

This example uses database `miningcore`, ownership schema `public`, application login `miningcore`
and a new database login `miningcore_recovery`. Substitute your deployment's names throughout.
Keep payout managers stopped while changing permissions. As the separate database administrator,
stage a new role **without LOGIN**. Configure authentication separately (for SCRAM use
psql's interactive password prompt, never a password on the command line):

```sql
CREATE ROLE miningcore_recovery NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
\password miningcore_recovery
ALTER ROLE miningcore_recovery IN DATABASE miningcore SET search_path TO public;
```

After the audit migration, follow the [restricted-role schema preflight](operator-schema-privileges.md).
From the verified source/archive root, put the next grants block, then
`ALTER ROLE miningcore_recovery LOGIN;`, then the entire acceptance block below in **one**
reviewed file. Run it non-interactively with `psql -X -1 -v ON_ERROR_STOP=1 -d miningcore -v expected_database=miningcore -v operator_sql_dir=/opt/miningcore/scripts/ops -f provision.sql`.
Set the expected database from inventory, not the connection itself. Use the absolute directory
containing both verified operator SQL files, readable by the OS account that actually runs psql.
Do not paste the blocks separately into an autocommitting session. For an existing login,
omit creation/password and LOGIN, but keep the transactional NOINHERIT step: older
instructions defaulted to INHERIT. Review memberships first; NOINHERIT does not remove them.
Repeat for each ownership schema, using a separate recovery login/search path where appropriate.
The audit schema is derived from the current ownership table, so do not copy an OID from another
database or an earlier restore. `SELECT, UPDATE` on ownership also permits its `ROW EXCLUSIVE`
lock; `SELECT` on payment history permits its `ACCESS SHARE` lock. No direct audit INSERT is needed.

<!-- BEGIN DEDICATED RECOVERY GRANTS -->
```sql
\set ON_ERROR_STOP on
\set restricted_role miningcore_recovery
SAVEPOINT mc_provision;
RELEASE SAVEPOINT mc_provision;
SET LOCAL search_path = pg_catalog, pg_temp;
\set preflight :operator_sql_dir '/check-public-schema-create.sql'
\i :preflight
ALTER ROLE miningcore_recovery NOINHERIT;
GRANT CONNECT ON DATABASE miningcore TO miningcore_recovery;
GRANT USAGE ON SCHEMA public TO miningcore_recovery;
GRANT SELECT, UPDATE ON public.payout_manager_ownership TO miningcore_recovery;
GRANT SELECT ON public.payment_batches TO miningcore_recovery;
SELECT 'miningcore_audit_' || 'public.payout_manager_ownership'::regclass::oid::text AS audit_schema \gset
GRANT USAGE ON SCHEMA :"audit_schema" TO miningcore_recovery;
GRANT SELECT ON :"audit_schema".payout_manager_recovery_events TO miningcore_recovery;
REVOKE EXECUTE ON FUNCTION :"audit_schema".record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text) FROM PUBLIC, miningcore;
GRANT EXECUTE ON FUNCTION :"audit_schema".record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text) TO miningcore_recovery;
```
<!-- END DEDICATED RECOVERY GRANTS -->

Repeat the public-schema preflight as well as the following read-only acceptance check
after each migration or restore. Save the acceptance check in your deployment automation and run it with
`psql -X -1 -v ON_ERROR_STOP=1 -d miningcore -v expected_database=miningcore -v operator_sql_dir=/opt/miningcore/scripts/ops -c 'SET TRANSACTION READ ONLY' -f recovery-permissions-check.sql` **after every migration
or restore and after reapplying the grants above**. A nonzero exit must block service activation.
It checks effective privileges, including PUBLIC/inherited grants, and rejects application membership
in any role with append access even if that membership is not inherited. Remove unintended role/grant paths
and rerun the check if it fails. Reapplying the audit migration restores the application's EXECUTE
grant; this check deliberately fails until that grant is revoked again.
This example requires a standalone recovery login with no other role memberships, administrative
attributes, audit-write privileges (including column grants), or audit-schema CREATE permission.
It also rejects ownership of the append function. Excess permissions must be removed and the check
rerun; do not relax it just to make deployment pass. It validates this recovery boundary, not every
possible privilege on unrelated database objects.

<!-- BEGIN DEDICATED RECOVERY CHECK -->
```sql
\set ON_ERROR_STOP on
\set restricted_role miningcore_recovery
\set login_check :operator_sql_dir '/check-financial-login.sql'
\i :login_check
SELECT 'miningcore_audit_' || 'public.payout_manager_ownership'::regclass::oid::text AS audit_schema \gset
SELECT format('%I.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)', :'audit_schema') AS append_function \gset
SELECT NOT has_function_privilege('miningcore', :'append_function', 'EXECUTE')
   AND NOT EXISTS (SELECT FROM pg_roles r WHERE pg_has_role('miningcore', r.oid, 'MEMBER')
       AND has_function_privilege(r.oid, :'append_function', 'EXECUTE'))
   AND has_database_privilege('miningcore_recovery', current_database(), 'CONNECT')
   AND has_schema_privilege('miningcore_recovery', 'public', 'USAGE')
   AND has_table_privilege('miningcore_recovery', 'public.payout_manager_ownership', 'SELECT')
   AND has_table_privilege('miningcore_recovery', 'public.payout_manager_ownership', 'UPDATE')
   AND has_table_privilege('miningcore_recovery', 'public.payment_batches', 'SELECT')
   AND has_schema_privilege('miningcore_recovery', :'audit_schema', 'USAGE')
   AND has_table_privilege('miningcore_recovery', format('%I.payout_manager_recovery_events', :'audit_schema'), 'SELECT')
   AND NOT has_table_privilege('miningcore_recovery', format('%I.payout_manager_recovery_events', :'audit_schema'), 'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
   AND NOT has_any_column_privilege('miningcore_recovery', format('%I.payout_manager_recovery_events', :'audit_schema'), 'INSERT,UPDATE,REFERENCES')
   AND CASE WHEN current_setting('server_version_num')::integer >= 170000 THEN NOT (
       has_table_privilege('miningcore_recovery', 'public.payout_manager_ownership', 'MAINTAIN') OR
       has_table_privilege('miningcore_recovery', 'public.payment_batches', 'MAINTAIN') OR
       has_table_privilege('miningcore_recovery', format('%I.payout_manager_recovery_events', :'audit_schema'), 'MAINTAIN'))
       ELSE true END
   AND NOT has_schema_privilege('miningcore_recovery', :'audit_schema', 'CREATE')
   AND EXISTS (SELECT FROM pg_roles WHERE rolname='miningcore_recovery' AND rolcanlogin
       AND NOT (rolinherit OR rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls))
   AND NOT EXISTS (SELECT FROM pg_roles r WHERE r.rolname <> 'miningcore_recovery'
       AND pg_has_role('miningcore_recovery', r.oid, 'MEMBER'))
   AND NOT EXISTS (SELECT FROM pg_proc p JOIN pg_roles r ON r.oid=p.proowner
       WHERE p.oid=to_regprocedure(:'append_function') AND r.rolname='miningcore_recovery')
   AND has_function_privilege('miningcore_recovery', :'append_function', 'EXECUTE') AS recovery_permissions_ok \gset
\if :recovery_permissions_ok
  \echo Dedicated recovery permission check passed
\else
  DO $$ BEGIN RAISE EXCEPTION 'Dedicated recovery permission check failed; keep payout managers stopped and review effective grants'; END $$;
\endif
```
<!-- END DEDICATED RECOVERY CHECK -->

Also connect with each actual login through the intended endpoint to verify authentication and TLS;
catalog permission checks do not test those. The automated check requires a restricted standalone
login; review unrelated table access and destination authentication separately.

For the operating-system boundary, create a separate account once on Ubuntu:

```console
sudo useradd --system --user-group --create-home --home-dir /var/lib/miningcore-recovery \
  --shell /usr/sbin/nologin miningcore-recovery
sudo install -d -o root -g miningcore-recovery -m 0750 /etc/miningcore-recovery
sudo install -o root -g miningcore-recovery -m 0640 /secure/staging/recovery.json \
  /etc/miningcore-recovery/config.json
sudo -u miningcore test ! -r /etc/miningcore-recovery/config.json &&
sudo -u miningcore-recovery test -r /etc/miningcore-recovery/config.json &&
sudo -H -u miningcore-recovery /usr/bin/dotnet /opt/miningcore/Miningcore.dll \
  -c /etc/miningcore-recovery/config.json --recover-payout-ownership
```

Prepare `/secure/staging/recovery.json` in an administrator-only location before running this example.
Use the same PostgreSQL endpoint/database, verified TLS settings and explicit timestamp mode as the
service, with `persistence.postgres.user` set to `miningcore_recovery` and its separate password.
The standalone recovery configuration can use `"pools": []`; do not copy wallet credentials into it.
Use console-only logging, for example `"logging": { "level": "info", "enableConsoleColors": false }`.
Omit service file targets under `/var/log/miningcore`; do not grant the recovery OS account access
to that directory. Standalone recovery uses console logging and ignores service file targets.
Keep both the staging file and installed configuration unreadable to `miningcore`, and do not add
the service account to the `miningcore-recovery` group or grant it sudo access to that identity.
Stop if either file-access check fails. The nologin shell prevents interactive login; an authorised
administrator uses sudo to run the explicit recovery command. Retain its console receipt in the
incident record. Normal service startup continues to use its original account and configuration.

### Payout recovery after a logical restore

`pg_dump`/`pg_restore`, logical replication and moves to a new database assign new relation OIDs.
The restored audit schema keeps its old OID-based name and historical receipts; it is not the
recovery endpoint for the new ownership table. Guided release safely refuses until its audit
migration is reapplied. `pg_upgrade` preserves OIDs, but still verify the audit boundary after an upgrade.

Before putting the restored database into service:

1. Keep all payout managers stopped, verify the restored ownership markers and financial records,
   and retain the full backup plus an inventory of every ownership schema and historical audit
   schema/event UUID. Record schema/table/function owners and intended application/recovery logins;
   explicitly review any different-administrator ownership or ambiguous OID mapping before activation.
   Record each exception's responsible administrator, resolved relation/endpoint mapping and effective
   permissions. Resolve and sign off each exception; an unexplained entry is not restore acceptance.
2. Run the restored candidate's `add_payout_recovery_audit.sql` as the separate administrator
   **for each ownership schema**, selecting that schema in the session's search path.
   Set the shell variable `MININGCORE_RESTORE_CANDIDATE_DIR` to the physical absolute path
   of the verified, immutable release directory for this restore (no symlinks or trailing slash).
   Never use the active `/opt/miningcore` symlink. Verify the release and its contents
   before running the command; checking that the file exists does not verify its origin.
   Confirm the restore endpoint and replace `miningcore_restore_test` with the restored
   database name, not the live database. For `public`:

   ```console
   test -n "${MININGCORE_RESTORE_CANDIDATE_DIR:-}" &&
   test "$MININGCORE_RESTORE_CANDIDATE_DIR" = "$(cd -P -- "$MININGCORE_RESTORE_CANDIDATE_DIR" && pwd -P)" &&
   test -f "$MININGCORE_RESTORE_CANDIDATE_DIR/migrations/add_payout_recovery_audit.sql" &&
   sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d miningcore_restore_test \
     -c 'SET search_path TO public' \
     -f "$MININGCORE_RESTORE_CANDIDATE_DIR/migrations/add_payout_recovery_audit.sql"
   ```

   Stop if any check or the migration fails. A successful migration creates
   the new OID's protected audit schema; it does not move, erase or rewrite historical receipts.
   Repeat the command for every other ownership schema; for example, use
   `-c 'SET search_path TO "second"'` for a schema named `second`. Migrating one schema can retire
   obsolete endpoints belonging to all restored schemas, but creates a replacement only for the
   selected schema. The others safely refuse guided release until their own migration is applied.
3. Retain all old `miningcore_audit_*` schemas for the incident/backup retention period. Their
   append functions still identify the old relation and must not be used for new recovery.
   Reapply grants using the atomic provisioning recipes and repeat the
   [public-schema preflight](operator-schema-privileges.md) for every dedicated recovery
   and wallet-operator login on the restored database before activation, even on PostgreSQL 15+.
   The migration automatically revokes EXECUTE from PUBLIC and non-owner grantees (including
   delegated grants) on obsolete append functions when the schema, history table and function
   are all owned by the administrator running it. It preserves historical rows and SELECT/USAGE.
   An OID that still identifies a `payout_manager_ownership` table in any schema is left alone,
   so other live ownership schemas keep working. Objects owned by another administrator and
   lookalike schemas are also left alone: review these and any OID-reuse ambiguity manually,
   revoking obsolete EXECUTE grants without changing history/read access. Verify old endpoints
   reject the application/recovery login even when it holds the payout lock. Reapply dedicated
   recovery-login grants/revocations after the migration, which restores the current endpoint's
   default application EXECUTE grant.
4. For each ownership schema, use its intended service-account/recovery login to verify the new
   endpoint and its permissions without releasing any owner (substitute that schema's qualified
   ownership relation in the query):

   ```sql
   WITH audit AS (
     SELECT 'miningcore_audit_' || 'public.payout_manager_ownership'::regclass::oid::text AS schema
   )
   SELECT schema,
     has_schema_privilege(current_user, schema, 'USAGE') AS can_use,
     has_table_privilege(current_user, format('%I.payout_manager_recovery_events', schema), 'SELECT') AS can_read,
     has_function_privilege(current_user, format('%I.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)', schema), 'EXECUTE') AS can_release
   FROM audit;
   ```

   All three should be true for the intended recovery login. An intentionally restricted ordinary
   application login may have `can_release=false`. Compare historical receipt UUIDs/counts against
   the backup, inspect ownership with the assistant and choose **Keep**. Do not clear a retained
   production marker just to test restore readiness. Finish migration and permission verification
   for every ownership schema, including manual review of excluded historical endpoints, before
   reactivating any payout manager.
5. In the isolated backup drill only, exercise a guarded release using synthetic ownership with
   wallets and mining services disabled. Confirm a new receipt appears in the new schema, old
   receipts remain intact, and missing/revoked audit permissions roll back the synthetic release.

The documented live lab automates a dump/restore with changed OIDs, refusal before migration,
post-migration release as the pool role, retirement of historical append permissions with read
access preserved, and preservation of the original receipt identities.
Only resume production after normal wallet reconciliation and startup checks succeed.

#### Cross-cluster release acceptance

Before deploying this feature in RC.2 or later, rehearse the restore between separately administered
PostgreSQL clusters using isolated staging systems that match the intended deployment. The automated
lab's two disposable databases exercise logical restore within one cluster; that result does not
verify the destination's independently managed roles, authentication, TLS or service configuration.

- Use synthetic financial data and test credentials, with production wallets and miners disconnected.
  Restore a full database including all ownership/audit schemas, owners and ACLs. Provision the intended
  destination roles and memberships explicitly; do not use `--no-owner` to bypass ownership errors.
- Complete the checklist above for every ownership schema using the destination administrator and
  intended application/recovery logins over the actual destination connection and authentication path.
  Record both cluster identities, source revision, backup identity, role mappings and resolved OID or
  administrative-ownership exceptions. Verify retained receipt identities and effective read/append
  permissions, including denial through obsolete endpoints and any dedicated-login restrictions.
- In this isolated rehearsal, verify guarded synthetic recovery, fresh ownership acquisition, normal
  accounting and clean shutdown with the destination's service units. Confirm exit-code 74/78 restart
  prevention and PostgreSQL ordering. Retain the results and administrator sign-off with the release
  acceptance record before production activation.

The rehearsal does not reconcile production wallets. Keep production ownership markers intact until
their own wallet/log evidence has been reconciled through the normal recovery procedure.

### Reconcile an uncertain or duplicate recovery receipt

A lost commit response is explicitly reported as **unknown**, with the attempted audit UUID.
Before retrying, inspect both the event and ownership row using a read-only database session:

```sql
SELECT * FROM miningcore_audit_12345.payout_manager_recovery_events
WHERE event_id = 'REPLACE_WITH_REPORTED_UUID';
SELECT * FROM payout_manager_ownership WHERE id = 1;
```

Replace `miningcore_audit_12345` with the protected audit schema printed by the assistant and
qualify ownership with its separately reported schema. Do not assume that a connection failure means the
release rolled back. A duplicate audit-event error also keeps protection: inspect the reported
owner/generation and historical receipt, then reconcile the earlier attempt. Do not delete the
receipt, clear ownership manually or repeatedly retry to bypass the conflict. Escalate an
inconsistent or pre-claimed record to the database administrator with the wallet evidence.
After confirmed recovery, start exactly one intended instance:

```console
sudo systemctl reset-failed miningcore
sudo systemctl start miningcore
sudo systemctl status miningcore --no-pager -l
```

The manual procedure below remains for diagnosis and older binaries; it does not create the new
assistant's audit event. Prefer guided release when the migrated version is installed.

### Manual diagnosis and recovery

Stop Miningcore before stopping or restarting its PostgreSQL server during planned maintenance. A
clean Miningcore shutdown clears the durable row; stopping PostgreSQL first destroys the guard
session and deliberately leaves the row owned. When PostgreSQL is local, the safe order is:

```console
sudo systemctl stop miningcore
sudo systemctl is-active miningcore
pgrep -af 'Miningcore|Miningcore.dll' || true
sudo systemctl stop postgresql
```

Use the reverse dependency order at startup: PostgreSQL first, then Miningcore. Adapt the service
name when the host runs a versioned PostgreSQL unit, a container or a remote database.

If startup reports a payout-ownership conflict, stop the automatic restart loop before diagnosing
it. Repeated restarts cannot clear the marker:

```console
sudo systemctl stop miningcore
sudo systemctl reset-failed miningcore
pgrep -af 'Miningcore|Miningcore.dll' || true
```

Run the following read-only queries against the exact database and role selected by
`persistence.postgres`. Miningcore does not configure a PostgreSQL schema explicitly; relation
resolution follows the application role's effective `search_path`. Prefer connecting as that role,
then record the resolved schema before inspecting any ownership data:

```console
psql -h REPLACE_WITH_HOST -U REPLACE_WITH_MININGCORE_ROLE \
  -d REPLACE_WITH_DATABASE -x -c "
SELECT current_database(),
       current_user,
       current_schema(),
       current_setting('search_path');

SELECT namespace.nspname AS resolved_schema,
       relation.relname AS resolved_relation
FROM pg_class relation
JOIN pg_namespace namespace ON namespace.oid = relation.relnamespace
WHERE relation.oid = to_regclass('payout_manager_ownership');"
```

Stop if the relation does not resolve or resolves to an unexpected schema. Replace
`REPLACE_WITH_SCHEMA` in this separate inspection command with the discovered `resolved_schema`:

```console
psql -h REPLACE_WITH_HOST -U REPLACE_WITH_MININGCORE_ROLE \
  -d REPLACE_WITH_DATABASE -x -c "
SELECT id, generation, owner_id, owner_host, owner_process_id,
       acquired, released
FROM REPLACE_WITH_SCHEMA.payout_manager_ownership
WHERE id = 1;"
```

Use the schema identifier exactly as PostgreSQL reports it. Double-quote mixed-case or otherwise
non-standard identifiers. Within the double-quoted `psql -c` shell command shown above, escape those
quotes as `\"PoolData\".payout_manager_ownership`. If an administrative role is required later for
the guarded update, keep using this explicitly inspected schema; do not rely on the administrator's
different `search_path`.

The companion advisory lock uses the stable two-key identity `19779, 5259609`. Inspect it without
trying to terminate its PostgreSQL backend:

```console
psql -h REPLACE_WITH_HOST -U REPLACE_WITH_MININGCORE_ROLE \
  -d REPLACE_WITH_DATABASE -x -c "
SELECT activity.pid AS postgres_backend_pid,
       activity.usename,
       activity.application_name,
       activity.client_addr,
       activity.backend_start
FROM pg_locks lock
JOIN pg_stat_activity activity ON activity.pid = lock.pid
WHERE lock.locktype = 'advisory'
  AND lock.database = (
      SELECT oid FROM pg_database WHERE datname = current_database()
  )
  AND lock.classid = 19779::oid
  AND lock.objid = 5259609::oid
  AND lock.objsubid = 2
  AND lock.granted;"
```

- A returned advisory-lock row means a live database session still owns payout processing. Locate
  the recorded host and process, confirm it is the expected Miningcore instance, and stop it
  cleanly. Never clear the durable row underneath it.
- No advisory-lock row plus a populated `owner_id` means the database session is gone but the
  durable marker remains. Confirm the process is absent on the recorded host and on every node
  configured for the same database.
- An empty `owner_id` means this explicitly inspected schema has no durable owner. If startup still
  reports a conflict, verify the database, application role and schema again.

Use the recorded acquisition time and the known stop or database-failure time to define a log
window with a safety margin. A process ID is supporting evidence only: numeric PIDs can be reused,
including across boots, and do not identify a container's host journal records reliably.

For a systemd deployment, select the unit and bounded time window together:

```console
sudo journalctl \
  -u miningcore.service \
  --since 'REPLACE_WITH_ACQUIRED_TIME_MINUS_MARGIN' \
  --until 'REPLACE_WITH_STOP_OR_DATABASE_FAILURE_TIME_PLUS_MARGIN' \
  --no-pager -o short-iso-precise
```

Also constrain the search to the relevant boot (`journalctl --list-boots` and `-b`) or
`_SYSTEMD_INVOCATION_ID` when that identity is available. Add `_PID=...` only after the unit,
boot or invocation, and time boundaries are established; never treat `_PID` alone as exact process
identity.

For a Docker deployment, first identify the exact container and logging driver, then use the same
bounded window:

```console
docker inspect --format '{{.Id}} {{.Name}} {{.HostConfig.LogConfig.Type}}' \
  REPLACE_WITH_CONTAINER
docker logs \
  --since 'REPLACE_WITH_ACQUIRED_TIME_MINUS_MARGIN' \
  --until 'REPLACE_WITH_STOP_OR_DATABASE_FAILURE_TIME_PLUS_MARGIN' \
  REPLACE_WITH_CONTAINER
```

When Docker uses the `journald` logging driver, query the recorded `CONTAINER_ID_FULL` or verified
`CONTAINER_NAME` plus the time window instead. A host PID is not the container identity.

```console
sudo journalctl \
  CONTAINER_ID_FULL=REPLACE_WITH_FULL_CONTAINER_ID \
  --since 'REPLACE_WITH_ACQUIRED_TIME_MINUS_MARGIN' \
  --until 'REPLACE_WITH_STOP_OR_DATABASE_FAILURE_TIME_PLUS_MARGIN' \
  --no-pager -o short-iso-precise
```

Miningcore may write payout-cycle evidence to `logging.logFile` instead of the console. If console
logging was disabled, or a file path was configured, inspect that file and its rotated files over
the same time window. An empty systemd or Docker log is not proof that no wallet submission occurred
until every configured logging destination and the correct service/container invocation have been
checked.

Review every payout cycle after ownership was acquired. If the log only reports `No balances over
configured minimum payout`, no wallet submission began. If it processed payable balances, reported
an unknown wallet outcome, lost transport after submission, or stopped during payment persistence,
reconcile the daemon or wallet transaction history with Miningcore's `payments` and
`payment_batches` records before proceeding. Do not repair balances or payment rows with ad-hoc SQL.

### Reconcile a Bitcoin-family payout

Use the bounded log window established above. The following read-only query lists transaction IDs
that Miningcore received from the wallet and durably persisted during that window. Replace the
schema and timestamps with the values already inspected; keep the explicit schema even when it is
`public`:

```sql
SELECT batch.poolid,
       batch.transactionconfirmationdata AS transaction_id,
       batch.created AS batch_created,
       COUNT(payment.id) AS recipient_count,
       COALESCE(SUM(payment.amount), 0) AS recorded_amount
FROM REPLACE_WITH_SCHEMA.payment_batches AS batch
LEFT JOIN REPLACE_WITH_SCHEMA.payments AS payment
  ON payment.poolid = batch.poolid
 AND payment.transactionconfirmationdata = batch.transactionconfirmationdata
WHERE batch.created >= TIMESTAMPTZ 'REPLACE_WITH_WINDOW_START'
  AND batch.created <= TIMESTAMPTZ 'REPLACE_WITH_WINDOW_END'
GROUP BY batch.poolid, batch.transactionconfirmationdata, batch.created
ORDER BY batch.created, batch.poolid, batch.transactionconfirmationdata;
```

Inspect the recorded recipients for one candidate transaction without changing accounting data:

```sql
SELECT poolid,
       address,
       amount,
       transactionconfirmationdata AS transaction_id,
       created
FROM REPLACE_WITH_SCHEMA.payments
WHERE poolid = 'REPLACE_WITH_POOL_ID'
  AND transactionconfirmationdata = 'REPLACE_WITH_TRANSACTION_ID'
ORDER BY id;
```

A `payment_batches` row, any public `payments` rows and the corresponding balance resets are committed
together. Miningcore deliberately omits active, positive-percentage `rewardRecipients` from public
payment history, so a batch with no matching `payments` rows can be valid when every balance
represented by that transaction belonged to an active reward recipient. A zero-percent entry is
inactive and remains visible in payment history if the same address earns a miner payout. This is
especially relevant to a per-recipient payout path in which one wallet transaction pays only one
reward recipient.

Treat a zero-public-payment batch as requiring reconciliation, not as corruption by itself. Inspect
the positive-percentage `rewardRecipients` configuration that was active at payout time, the
transaction's wallet outputs, the bounded Miningcore log and nearby `balance_changes` rows whose
usage is
`Balance reset after payment`. Current configuration alone is insufficient if reward recipients
changed after the payout, and timestamp proximity is supporting evidence rather than a transaction-ID
link. If any represented wallet recipient was not an active, positive-percentage reward recipient,
or the evidence is incomplete, stop and investigate before releasing ownership.

```sql
SELECT poolid,
       address,
       amount,
       usage,
       created
FROM REPLACE_WITH_SCHEMA.balance_changes
WHERE poolid = 'REPLACE_WITH_POOL_ID'
  AND usage = 'Balance reset after payment'
  AND created >= TIMESTAMPTZ 'REPLACE_WITH_BATCH_TIME_MINUS_MARGIN'
  AND created <= TIMESTAMPTZ 'REPLACE_WITH_BATCH_TIME_PLUS_MARGIN'
ORDER BY created, id;
```

No matching batch does **not** prove that the wallet submitted nothing. When a transport failure
loses the wallet response, Miningcore may never receive the transaction ID and therefore cannot
persist it; use the unknown-ID procedure below.

For a known transaction ID, query the node mempool and the exact wallet that Miningcore uses. These
commands are read-only. Supply the same RPC authentication, network and wallet-selection arguments
as the production daemon; omit `-rpcwallet` only when that daemon has no named wallet:

```console
TXID='REPLACE_WITH_TRANSACTION_ID'

bitcoin-cli getmempoolentry "$TXID"
bitcoin-cli -rpcwallet='REPLACE_WITH_WALLET' gettransaction "$TXID" true
```

Interpret the two results together:

- A valid `getmempoolentry` result means the node accepted the transaction. An `unbroadcast: true`
  field only means that no peer has acknowledged initial relay yet; it is not a wallet-only payout.
- `getmempoolentry` returning transaction-not-found while `gettransaction` reports positive
  confirmations means the payout is mined and completed.
- Transaction-not-found plus zero confirmations means the wallet knows the transaction but the
  node has not accepted or mined it. Inspect `walletconflicts`, the raw transaction and daemon
  configuration before deciding whether to rebroadcast it.
- Negative confirmations or a non-empty conflicting-wallet transaction require conflict
  reconciliation. Do not clear ownership merely because the original transaction is absent.

For an unknown transaction ID, search the production wallet over the same bounded UTC window.
Increase the `listtransactions` count when the wallet has more than 1,000 recent entries. The `jq`
filter is optional but makes sent transactions easier to group by ID:

```console
FROM_EPOCH=$(date --utc --date='REPLACE_WITH_WINDOW_START' +%s)
TO_EPOCH=$(date --utc --date='REPLACE_WITH_WINDOW_END' +%s)

bitcoin-cli -rpcwallet='REPLACE_WITH_WALLET' \
  listtransactions '*' 1000 0 true |
jq --argjson from "$FROM_EPOCH" --argjson to "$TO_EPOCH" '
  [.[]
   | select(.category == "send")
   | select(.time >= $from and .time <= $to)]
  | group_by(.txid)
  | map({
      transaction_id: .[0].txid,
      time: .[0].time,
      confirmations: .[0].confirmations,
      wallet_conflicts: .[0].walletconflicts,
      recipients: map({address, amount, fee})
    })'
```

Compare candidate recipients and amounts with the bounded Miningcore logs and the unpaid balances
that triggered the cycle. Wallet send amounts are normally negative, fees may appear on only one
entry, and a single `sendmany` transaction can have several recipient entries. Run the known-ID
queries for every candidate. If the initial search finds nothing, expand the wallet-history range
and inspect daemon or RPC-proxy logs; absence from the first page is not proof of no submission.

If a known transaction is wallet-only, fully signed, conflict-free and confirmed to be the exact
persisted payout, rebroadcasting the **same raw transaction** preserves its transaction ID. Inspect
its decoded outputs before taking the mutating step:

```console
RAW_TX=$(bitcoin-cli -rpcwallet='REPLACE_WITH_WALLET' \
  gettransaction "$TXID" true | jq -er '.hex')

bitcoin-cli decoderawtransaction "$RAW_TX"
# After verifying every output and correcting the cause of failed relay:
bitcoin-cli sendrawtransaction "$RAW_TX"
```

Never run `sendmany` or `sendtoaddress` as a substitute for rebroadcasting a known payout: those
commands create a new financial operation. If the original transaction cannot safely be broadcast,
document and complete an operator-approved compensation procedure before releasing ownership. Do
not alter Miningcore balances, payments or batch rows ad hoc.

After proving that every previous payout manager is dead and completing any required wallet
reconciliation, release only the owner token and generation that were inspected. Run this block in
`psql` after replacing the explicitly inspected schema, owner token and generation placeholders.
The transaction-level advisory lock prevents a new payout manager from racing the release, and the
expected token/generation prevents an operator from clearing a newer owner accidentally:

```sql
BEGIN;

DO $recovery$
DECLARE
    released_rows integer;
BEGIN
    IF NOT pg_try_advisory_xact_lock(19779, 5259609) THEN
        RAISE EXCEPTION 'A payout manager still holds the advisory lock';
    END IF;

    UPDATE REPLACE_WITH_SCHEMA.payout_manager_ownership
    SET owner_id = NULL,
        owner_host = NULL,
        owner_process_id = NULL,
        released = now()
    WHERE id = 1
      AND generation = REPLACE_WITH_INSPECTED_GENERATION
      AND owner_id = 'REPLACE_WITH_INSPECTED_OWNER_UUID'::uuid;

    GET DIAGNOSTICS released_rows = ROW_COUNT;

    IF released_rows <> 1 THEN
        RAISE EXCEPTION 'The inspected payout-manager owner changed; release aborted';
    END IF;
END
$recovery$;

COMMIT;
```

Start exactly one intended payout manager and confirm that it acquires the next ownership
generation, remains active through a complete payout interval, and starts every expected pool:

```console
sudo systemctl start miningcore
sudo systemctl status miningcore --no-pager
sudo journalctl -u miningcore --since '10 minutes ago' --no-pager
```

### Restart-only payout pause

This option requires a binary containing the payout-pause fix (added in v0.4.0-rc.2).
The v0.4.0-rc.1 binary does not implement it. Verify the selected binary's generated schema
(`--generate-config-schema`) includes `ClusterPaymentProcessingConfig.properties.paused`
before relying on it. Never roll back to an older binary with a paused configuration: an unknown
flag may be ignored. On an older binary, keep mining stopped during full payout recovery.

Use the read-only pre-start helper against the **same apphost and configuration paths** that
will be used by the service. After positively confirming every payout-capable process is stopped,
record the node/service inventory, selected binary versions and check results in the incident record:

```console
python3 scripts/release/verify-payout-pause-support.py --binary /opt/miningcore/Miningcore --config /etc/miningcore/config.json --all-payout-nodes-stopped
```

A failed check must prevent service startup. The helper executes only schema generation and the
safe configuration diagnostic command; it rejects missing/unsupported pause properties, unknown-field
permissiveness, and a configuration that is not explicitly enabled and paused. It checks the
installed `config.schema.json` beside the apphost as well as the generated schema, and requires
those schemas to match. A missing, stale or edited installed schema blocks the check. Schema generation
also enforces the patched runtime requirement. Use a trusted binary; this is capability validation,
not an authenticity check. The flag is an operator attestation, not remote process discovery.
Repeat on each node before its paused restart, keep the same files in place, and do not let another
service manager or deployment controller restart an unchecked node. This version rejects unknown
cluster payment-processing fields; older already-shipped binaries cannot gain that protection.

Use immutable versioned paths for the **whole release** and incident configuration, not a mutable
`current` symlink. Freeze deployment controllers and make those files non-writable by the service
identity before checking them; do not replace them between checking and starting. The helper detects
changes to the apphost, installed schema and configuration during verification, but cannot make a
later launch atomic or authenticate the release/dependencies. Optionally add
`--receipt /protected/incident/node-pause-check.json` to save their resolved paths and SHA-256 hashes.
The receipt must be a new file; existing files are never overwritten. Keep it private with the
incident record (and restrict its directory/Windows ACL); configuration hashes are not public
telemetry or proof that those exact bytes were subsequently launched.

For systemd, install the helper at a root-owned versioned path and use a temporary pause-only
drop-in that runs it immediately before the same apphost/configuration. Example paths below must
be replaced with the immutable paths actually deployed; retain the service's existing user,
database ordering and other hardening. After confirming the all-node stop inventory, an operator
can install this drop-in and reload systemd:

The embedded attestation records that initial inventory check; it does not reconfirm remote
node state on a later start. Keep the unit disabled for automatic boot activation while this
temporary drop-in is installed, and prevent dependency-triggered or external automatic starts.
Before every manual start, including after a reboot, repeat the all-node stop inventory and
pre-start verification. `Restart=no` alone does not prevent boot or dependency activation.

```ini
[Service]
Restart=no
ExecStartPre=/usr/bin/python3 /usr/local/libexec/miningcore/rc2/verify-payout-pause-support.py --binary /opt/miningcore/releases/rc2/Miningcore --config /etc/miningcore/incidents/pause/config.json --all-payout-nodes-stopped
ExecStart=
ExecStart=/opt/miningcore/releases/rc2/Miningcore -c /etc/miningcore/incidents/pause/config.json
```

An unsuccessful `ExecStartPre` prevents `ExecStart`; do not prefix the check with `-` to ignore
failure. `Restart=no` makes this incident procedure operator-controlled: the packaged main-process
`RestartPreventExitStatus` does not apply to pre-start commands. See
[systemd's startup-command contract](https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html#ExecStartPre=).
Do not put a fixed receipt filename in a restartable unit, since the second exclusive creation
would fail. Remove the pause-only override only during the controlled resume procedure below;
otherwise it intentionally refuses an unpaused configuration. This narrows the deployment race,
but still depends on immutable files and does not discover other payout-capable nodes.

Before restarting mining during wallet recovery, stop **every** payout-capable process using the
database and wallets, including relay senders. Confirm they are stopped; editing a file does not
pause a running process or cancel a transaction already sent. Retain the durable ownership marker
until the preceding reconciliation procedure is complete.

On each node that could run payouts, keep cluster `paymentProcessing.enabled: true` and set
`paymentProcessing.paused: true`. Keep both LTC and DOGE pool payment configurations enabled,
including their original payout schemes, recipients and arithmetic settings. Disabling these pool
switches is rejected before Stratum startup and through the administrative API while an enabled
merged-mining relationship requires them. Put `paused` only inside the cluster `paymentProcessing`
object, never at the document root, directly inside a pool object, or inside a pool's payment
settings. Those misplaced keys are
hard errors, even with alternative casing. The same pause works for direct, relay sender and
relay receiver/recorder nodes. A dedicated sender may retain its existing cluster-disabled
configuration instead; that is not permission to disable pool accounting, and PPS still requires
cluster processing enabled.

Apply this **fragment** to the existing complete configuration (do not replace it):

```json
{
  "paymentProcessing": {
    "enabled": true,
    "paused": true
  }
}
```

Restart and verify the startup warning that payment processing is paused, both expected pools are
online, and accepted work is reaching PostgreSQL. No payout manager is registered, acquires a lease,
clears an owner, or initiates a wallet payout in this process. An unrelated enabled pool cannot
override the pause. This is a process configuration, not a distributed database switch: a different
unpaused node can still pay. Keep all such nodes stopped or paused.
A separate [database-wide emergency-stop proposal](https://github.com/NINJAK1DD/miningcore/issues/291)
tracks that additional capability; it is not implemented by this flag.

The entire payout-manager pipeline is suspended: pending-block classification, uncertain-candidate
reconciliation, maturity processing, block-reward balance allocation, wallet payouts and retention.
Mining-side operations continue: ordinary shares, paired PROP/PPLNS effort, synchronous PPS
liability/balance credits, accepted/uncertain candidate persistence, SOLO beneficiary attribution
and recovery journals. Database/schema, local recovery ownership and fail-stop checks still apply.
Relay transport guarantees are unchanged; pausing does not add replay to ordinary PUB/SUB shares.
Direct Bitcoin SOLO rewards paid in the block coinbase are **unaffected**, including on a cluster
that also runs custodial LTC/DOGE pools. Their payout-manager maturity/reorg tracking is paused,
but miners can still receive on-chain coinbase rewards. Stop mining if all such rewards must stop.

The metric `miningcore_payout_processor_paused` is 1 only when this process has an otherwise
configured processor that is paused; it is 0 on an unconfigured sender or node without participating
pools. The gauge can only be scraped when the API metrics endpoint is enabled and reachable;
otherwise the five-minute log warning is the available signal. Alert on a sustained value of 1
where metrics are exposed, and retain the warning. API payment enable/disable
routes return 409 during a pause and cannot resume the processor. The automatic recovery prompt
is suppressed while paused; `--recover-payout-ownership` remains an explicit operator action.

Monitor storage, pending blocks, PPS liabilities and reserves. Stop mining if durable accounting is
unavailable or reserves/storage cannot cover the pause. Keep the pause shorter than the configured
share-accounting replay horizon: stopping retention does not extend replay acceptance limits.

To resume, stop the paused process, inspect/import outstanding journals under the normal recovery
procedure, reconcile uncertain wallet transactions against durable balances/payment evidence, and
complete the explicit stale-owner procedure above if needed. Never automatically clear or overwrite
ownership. Set `paused: false` (or remove it) on **exactly one** designated payout node and restart.
Other nodes remain paused or use their valid sender-only configuration. Normal advisory-lock and
durable-marker acquisition still gate startup; pending candidates/balances use the existing
idempotent processing paths. Verify the new ownership generation and a complete payout cycle
before declaring recovery complete. If reconciliation cannot be completed safely, remain paused or
keep mining stopped.

## Routine inspection

```console
psql -h 127.0.0.1 -U miningcore -d miningcore
```

```sql
\dt
SELECT poolid, blockheight, status, type, created
FROM blocks
ORDER BY created DESC
LIMIT 20;

SELECT poolid, address, amount, created
FROM payments
ORDER BY created DESC
LIMIT 20;

SELECT poolid, count(*) AS credits,
       sum(calculatedamount) AS exact_pps_liability,
       sum(creditedamount) AS posted_balance_amount
FROM pps_share_credits
GROUP BY poolid
ORDER BY poolid;

SELECT poolid, count(*) AS projected_shares,
       count(DISTINCT accountingid) AS accounting_groups
FROM shares
WHERE accountingid IS NOT NULL
GROUP BY poolid
ORDER BY poolid;

SELECT count(*) AS groups_with_excess_projection_rows
FROM share_accounting_groups groups
WHERE (SELECT count(*) FROM shares
       WHERE shares.accountingid = groups.accountingid)
      > groups.projectioncount;
```

The accounting group and PPS credit tables are replay evidence and are not ordinary share
retention tables. Settled PROP/PPLNS/PPS share rows may be deleted by payout cleanup, so a healthy
group may retain any subset of its original projections as the two pools cross independent payout
boundaries. Miningcore authenticates every remaining projection against the original payload and
accepts the subset on a retry. The group receipt proves the original projections were committed in
one transaction; an excess or conflicting row still fails closed. Do not delete these records with
an independent shares-retention job. Miningcore retires them only after the configured replay
horizon has passed and rejects older evidence before it can create another liability.

Use these queries for inspection only. Never repair balances or payments with ad-hoc SQL.

## Share-accounting retention and sizing

`paymentProcessing.shareAccountingRetentionDays` defaults to 30 days. It must exceed the longest
supported relay outage, recovery-journal retention and incident-response window. Once the horizon
passes, Miningcore rejects the old envelope and its payout-manager maintenance pass prunes the
corresponding `pps_share_credits`, PPS `balance_changes`, and orphaned
`share_accounting_groups` after an additional one-day safety margin. A transaction-locked
`share_accounting_prune_state` keyset cursor advances the bounded group scan past still-referenced
PROP/PPLNS or long-retention rows and wraps after reaching the expiry tail. Pinned groups therefore
remain protected without permanently starving later eligible receipts. Registration also enforces the
replay cutoff inside the accounting transaction: an expired new ID is rejected, while a retained
receipt can still prove an already committed replay. Statistical-share and evidence deletes are
index-supported and limited by `paymentProcessing.shareAccountingPruneBatchSize` per pool/table and
payout cycle. The default is 50,000 rows and startup permits 1,000 through 100,000; a warning means an
unexamined expiry window remains and later cycles will continue scanning it. Referenced rows at
the scanned tail do not produce a false backlog warning. One maintenance transaction can process the
configured limit for each PPS pool and each global evidence table, so multiply the possible work by
the number of PPS pools before increasing the setting. An oversized multi-pool transaction can hold
back vacuum progress even though every individual delete is bounded. Per-recipient
`pps_credit_remainders` remain because they carry exact
sub-unit value and grow with recipients, not shares. PPS statistical rows use the separate per-pool
`ppsShareRetentionDays` setting (default 7) and are pruned even when the pool finds blocks; block
settlement never shortens that statistical window.

Approximate row creation at 20 accepted accounting envelopes per second is:

| Evidence | Rows/day | Rows at 30 days |
| --- | ---: | ---: |
| Accounting groups | 1,728,000 | 51,840,000 |
| PPS credits, one PPS projection | 1,728,000 | 51,840,000 |
| PPS balance changes, upper bound | 1,728,000 | 51,840,000 |
| PPS credits/changes, two PPS projections | 3,456,000 each | 103,680,000 each |

Actual disk cost depends on addresses, indexes, PostgreSQL settings and vacuum state. Measure it:

```sql
SELECT relname,
       pg_size_pretty(pg_total_relation_size(relid)) AS total_size,
       n_live_tup
FROM pg_stat_user_tables
WHERE relname IN ('share_accounting_groups', 'share_accounting_prune_state',
                  'pps_share_credits', 'pps_credit_remainders',
                  'balance_changes', 'shares')
ORDER BY pg_total_relation_size(relid) DESC;
```

At the default 600-second payout interval, a 50,000-row batch can retire 7.2 million rows per table
per day. That exceeds the table-specific 3.456-million-row upper bound in the two-PPS-projection
example above. For another interval or workload, choose at least:

```text
peak rows created per second in the busiest pruned table × paymentProcessing.interval
```

and retain operational headroom for catch-up after downtime. Keep the value bounded rather than
turning retention into one unbounded transaction. A persistent backlog warning means creation is
outpacing the selected capacity or referenced rows are still being swept; inspect table counts and
the cursor before increasing the batch.

If policy requires audit retention beyond the live replay horizon, stop Miningcore at a planned
boundary, take and verify the normal custom-format database backup, and export the expiring rows
before restarting. Record the UTC cutoff and archive checksum with the backup:

```console
cutoff='2026-08-01T00:00:00Z'
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore \
  --csv -c "SELECT * FROM share_accounting_groups WHERE created <= '$cutoff' ORDER BY created, accountingid" \
  > share-accounting-groups.csv
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore \
  --csv -c "SELECT * FROM pps_share_credits WHERE created <= '$cutoff' ORDER BY created, accountingid, poolid" \
  > pps-share-credits.csv
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore \
  --csv -c "SELECT * FROM balance_changes WHERE usage='PPS share credit' AND created <= '$cutoff' ORDER BY created, id" \
  > pps-balance-changes.csv
sha256sum share-accounting-groups.csv pps-share-credits.csv \
  pps-balance-changes.csv > share-accounting-archive.sha256
sha256sum --check share-accounting-archive.sha256
```

Keep the files protected like wallet/accounting data. Do not manually delete the live rows; allow
Miningcore's ordered maintenance transaction to do so after the same cutoff becomes eligible.

## Advanced share-table partitioning

The optional packaged `/opt/miningcore/migrations/createdb_postgresql_11_appendix.sql` converts
`shares` to a list-partitioned layout. This can improve a large multipool cluster because most
Miningcore queries are scoped to one pool. It is not needed for a first installation or a small
pool.

> [!CAUTION]
> The appendix deletes and rebuilds `shares`. Stop every recorder and recovery importer first.
> Take a verified, restorable backup and practise the complete procedure on a restored database.
> Do not run it against a live production database with active writers.

### 1. Back up the shares and record the baseline

Create both the normal full backup described above and a focused shares archive:

```console
sudo -u postgres pg_dump -Fc -d miningcore -t public.shares \
  > shares-before-partition.dump
pg_restore --list shares-before-partition.dump > /dev/null
```

Record the count for every pool so the restored result can be compared:

```console
sudo -u postgres psql -d miningcore -c "
SELECT poolid, count(*)
FROM public.shares
GROUP BY poolid
ORDER BY poolid;"
```

### 2. Convert the parent table

With Miningcore stopped:

```console
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore \
  -f /opt/miningcore/migrations/createdb_postgresql_11_appendix.sql
```

The script is transactional, but a successful run intentionally leaves the new parent empty and
without child partitions.

### 3. Create one partition for every pool ID

This step is mandatory. The text in `FOR VALUES IN (...)` must exactly match the pool's `id` in
`config.json`. The child table name is an ordinary PostgreSQL identifier and may replace hyphens
with underscores:

```console
sudo -u postgres psql -v ON_ERROR_STOP=1 -d miningcore
```

```sql
SET ROLE miningcore;

CREATE TABLE public.shares_btc1_solo
PARTITION OF public.shares
FOR VALUES IN ('btc1-solo');

CREATE TABLE public.shares_ltc1_solo
PARTITION OF public.shares
FOR VALUES IN ('ltc1-solo');

CREATE TABLE public.shares_doge1_solo
PARTITION OF public.shares
FOR VALUES IN ('doge1-solo');

RESET ROLE;
```

Use your actual enabled pool IDs, not the examples. Before enabling a new pool, stop every recorder
and payout owner using this database and reconcile outstanding recovery journals on the original
partition layout. Create the partition while those writers remain stopped, then restart them so
they bind the new layout. Only `shares` supports declarative partitioning; do not partition
other financial tables or use inheritance children for them. Merged mining creates one ordinary auxiliary projection for every attributed proof,
so the auxiliary pool always needs a partition even when its direct Stratum listener is disabled.

Miningcore now checks this during startup on direct recorder nodes, share-relay receivers and
recovery imports. Normal startup checks enabled pool IDs; recovery checks every configured recovery
pool ID because enabled state is deliberately discarded. A missing partition fails before Stratum
opens or recovery data is imported. Sender-only share-relay nodes skip this local check because their
ordinary shares are recorded elsewhere.

A PostgreSQL `DEFAULT` partition is also routable and therefore passes the preflight, but dedicated
per-pool partitions preserve the performance and operational isolation this layout is intended to
provide.

### 4. Restore and verify the shares

Restore the saved rows only after every required partition exists:

```console
sudo -u postgres pg_restore --exit-on-error --data-only \
  --table=public.shares -d miningcore shares-before-partition.dump
```

List the partition bounds and owners:

```console
sudo -u postgres psql -d miningcore -c "
SELECT child.relname AS partition_name,
       pg_get_userbyid(child.relowner) AS owner,
       pg_get_expr(child.relpartbound, child.oid) AS partition_bound
FROM pg_inherits
JOIN pg_class parent ON parent.oid = inhparent
JOIN pg_class child ON child.oid = inhrelid
WHERE parent.oid = 'public.shares'::regclass
ORDER BY child.relname;"
```

Repeat the per-pool count query from step 1 and compare every result before restarting Miningcore.
Keep the backup until normal share persistence and statistics have been observed successfully.
