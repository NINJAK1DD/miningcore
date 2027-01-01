# Litecoin–Dogecoin merged mining

Miningcore can run Litecoin as the parent Scrypt pool and submit the same proof of work to Dogecoin
through AuxPoW.

| Task | Section |
| --- | --- |
| Configure pools and miner logins | [Requirements and miner login](#requirements-and-miner-login) |
| Understand share and block accounting | [Share and block accounting](#share-and-block-accounting) |
| Diagnose auxiliary address rejection | [Auxiliary-address policy](#auxiliary-address-policy) |
| Diagnose template fallback or timeouts | [Template refresh](#template-refresh) |
| Apply database migrations | [Database migrations](#database-migrations) |
| Deploy relays and payout ownership | [Relay and payout ownership](#relay-and-payout-ownership) |
| Validate before production | [Pre-production validation](#pre-production-validation) |

For incident-first routing, use [Troubleshooting](troubleshooting.md).

## Requirements and miner login

The required relationship is:

- Litecoin and Dogecoin are separate enabled pools with unique IDs.
- Each pool independently uses `SOLO`, `PPS`, `PROP` or `PPLNS`; mixed schemes are supported.
- Both pool-level `paymentProcessing.enabled` switches remain true, including during recovery.
- Direct and relay receiver/recorder nodes set cluster-level `paymentProcessing.enabled` to `true`.
- Dogecoin supplies its daemon, wallet address, block classification and payout pipeline.
- Litecoin references that Dogecoin pool through `mergedMining`.
- Non-SOLO Dogecoin pools set `requireAuxAddress: true`.

To temporarily suspend payouts while continuing durable mining/accounting, use cluster
`paymentProcessing.enabled: true, paused: true` and restart. This suspends the entire local payout
pipeline, including reconciliation and retention, while PPS liabilities and paired effort still
commit. Apply the [payout-pause runbook](database.md#restart-only-payout-pause) across direct and relay
nodes; a local pause does not stop another node's wallet activity. The previous procedure that
disabled the two pool switches is unsupported and now fails deployment validation before listeners.

```json
"mergedMining": {
  "enabled": true,
  "auxPoolId": "doge-solo",
  "addressParameter": "doge",
  "requireAuxAddress": true,
  "auxiliaryTemplatePollTimeoutMs": 500
}
```

Connect miners only to the Litecoin Stratum endpoint.

- Username: `LTC_ADDRESS.worker`
- Password: `d=65536;doge=DOGE_ADDRESS`

The Dogecoin daemon mines rewards to the configured Dogecoin pool wallet. Miningcore records the
password-supplied Dogecoin address as the auxiliary beneficiary. SOLO pays that address when its
candidate matures; pooled schemes use the auxiliary projection in Dogecoin's own accounting history.

## Share and block accounting

### Share publication and candidate persistence

A new parent job is generated when either chain changes. Each submitted Scrypt proof is checked
against both targets.

After proof validation:

1. Miningcore publishes one authoritative envelope containing correlated Litecoin and Dogecoin
   accounting projections before either daemon submission.
2. Litecoin and Dogecoin submissions run independently.
3. Each accepted or transport-uncertain block is synchronously persisted as a block-only candidate
   when its own submission completes.
4. Block candidates do not wait for the ordinary five-second share batch or ZeroMQ relay.

A slow or failed peer-chain path therefore cannot suppress ordinary accounting or move it beyond
the parent effort boundary. The recorder commits both projections and any PPS liabilities in one
PostgreSQL transaction. A duplicate envelope is authenticated by its durable UUID and payload hash,
then suppressed. A conflicting replay stops instead of crediting one side. A replay after one pool
has independently pruned its settled projection is also suppressed safely: the durable group receipt
proves the original pair was committed atomically, and every still-retained row is re-authenticated.

The parent projection belongs to the Stratum username and the auxiliary projection belongs to the
validated password address. They retain one timestamp, worker, session, source and achieved proof,
but use their own pool ID, normalized assigned/actual difficulty, network difficulty, template
height and spendable template reward. PROP therefore reads only its pool's round, and PPLNS builds
each window from that pool's projected shares and network difficulty.

### PPS liability contract

PPS becomes a liability when the accepted share envelope and balance update commit—not when a block
is found. For assigned difficulty `d`, chain network difficulty `D`, spendable template reward `B`,
and positive reward-recipient fraction `f`, the exact calculated liability is `(1 - f) * d / D * B`,
following the PPS contract in Meni Rosenfeld's
[Analysis of Bitcoin Pooled Mining Reward Systems](https://arxiv.org/abs/1112.4980).
Miningcore records it at 24 decimal places, rounds the payable balance down to the database's 12
decimal places, and carries the remainder per pool and miner. Actual above-target luck does not
increase the credit.

Rejected, stale and orphaned blocks do not reverse PPS credits; confirmed blocks do not add them a
second time. This transfers variance, reorg, daemon, wallet, liquidity and insolvency risk to the
operator. Maintain a separately monitored reserve able to cover miner balances during an extended
unlucky period. Reward recipients remain chain-local and reduce the PPS miner basis before the
liability is created.

### Block states and notifications

Merged Litecoin parent rows use explicit block types: `merged-parent` once accepted and
`merged-parent-uncertain` while an ambiguous parent submission awaits reconciliation. Dogecoin rows
use `auxpow` once accepted and `auxpow-claim` while a proof-specific claim is unresolved. Uncertain
rows are excluded from public block totals, last-block timestamps and effort boundaries, and do not
emit normal block-found notifications. A promoted claim emits that notification only after its
database transaction commits. Losing, expired or superseded claims do not emit the ordinary orphan
notification because they were never announced as found blocks.

On both direct and relay nodes, payout processing defers a new merged-parent row for one minute so
the ordinary five-second share buffer settles before effort or terminal status is frozen. Effort
ranges use an inclusive upper boundary, including the winning share at the exact block timestamp
without overlapping the previous interval.

### Submission reconciliation

If acceptance or the coinbase transaction is not yet available, the block stores a reconciliation
marker. The payout classifier retries `getblock` and replaces the marker with the coinbase
transaction ID before monitoring maturity.

Dogecoin proof attribution is required for both transport-ambiguous and Boolean
`submitauxblock: true` responses. A DOGE candidate is finalized only when the active child block's
`auxpow.parentblock` matches the submitted parent header. Missing proof data creates a proof-specific
claim instead of trusting the Boolean response; a different parent proof means this miner lost.
Finding the child hash alone is not sufficient.

Dogecoin blocks with `confirmations = -1` are inactive or orphaned, not payable accepted blocks.
Multiple claims can coexist for one child hash, but only the matching proof can become the finalized
AuxPoW row. Uncertain submissions need at least three definitive misses and 30 minutes before they
expire as orphaned. Active responses that repeatedly omit `auxpow.parentblock` use the same guard.

An exact active block is never orphaned merely because the daemon or RPC proxy temporarily omits its
transaction list. Coinbase lookup remains pending until the transaction ID appears or the block is
inactive or definitively absent.

## Auxiliary-address policy

### Address validation

When `requireAuxAddress` is true:

- authorisation fails when the address is missing or Dogecoin rejects it;
- a process-local cache retains up to 4096 positively validated addresses;
- a reconnect with an exact cached address may continue through a temporary validation-RPC outage;
- a new or unseen address still fails closed; and
- changing the address requires reconnecting.

The cache is not persisted and is empty after restart. Keep the Dogecoin pool enabled so its normal
classifier, maturity checks and payout processor can handle auxiliary blocks.

When `requireAuxAddress` is false, a worker that omits `doge=` mines Litecoin only. This is allowed
only when Dogecoin is SOLO. Miningcore does not submit an otherwise qualifying DOGE candidate or
credit a fallback address. Pooled Dogecoin accounting refuses this configuration at startup because
accepted unattributed work would create an unowned liability.

### Pool configuration safeguards

Pool ordering does not matter because enabled coin templates are assigned before pool configuration.
Other safeguards are:

- `addressParameter` is trimmed, defaults to `doge` when blank, and cannot be `d` or contain `;` or
  `=`.
- A definitively invalid DOGE login uses the normal failed-login ban path.
- A temporary validation-RPC failure returns a server error without banning the miner, unless the
  exact address was already validated by this process.
- When several Dogecoin daemon endpoints are configured, Miningcore warns and uses the first.
  Configure one authoritative auxiliary endpoint rather than assuming failover.

## Template refresh, submission and shutdown

### Template refresh

The parent pool polls both templates even when Bitcoin Template Stream is configured, because parent
notifications do not include Dogecoin tip changes. Stream events trigger a refresh; they are not
treated as authoritative snapshots.

Miningcore accepts a freshly fetched Litecoin template with a different `previousblockhash` even if
its height decreased, because that can be a valid active-chain reorganisation. It caches the
successful startup Dogecoin template to seed the first combined job. After that, the last valid DOGE
template allows fresh LTC jobs to continue through a temporary auxiliary-daemon outage.

Before the first combined job is verified, a failed parent or auxiliary refresh cannot satisfy a
forced rebroadcast. Miningcore keeps the pool's Stratum listeners reserved but inactive until a
usable merged job is published. Once verified work exists, a transient parent failure may
rebroadcast that job, and an auxiliary failure may build fresh parent work from the last valid DOGE
template under the degraded-state policy below.

The shared Bitcoin-family publication boundary also rejects any specialized-manager update that
would otherwise publish without a verified current job. Miningcore logs this waiting state once per
pool start rather than repeating it on every refresh. Shutdown cancellation cannot release a final
rebroadcast through this boundary.

Startup, recurring polling, address validation, submission and ambiguity lookup have separate
timeouts. `auxiliaryTemplatePollTimeoutMs` controls recurring Dogecoin `createauxblock` calls and
defaults to 500 ms; startup synchronization retains its separate ten-second deadline.

When a startup or recurring request exceeds its deadline, Miningcore reports
`timed out after N ms` rather than the transport client's generic `Cancelled` text. Host or
shutdown cancellation is classified separately and does not place the auxiliary-template path
into a degraded state. A timeout or other failed refresh reuses the last valid DOGE template so
Litecoin mining can continue; the first fallback logs `Auxiliary template update failed`. Recovery
is logged only after a fresh template is successfully installed or a fresh response reconfirms the
already-installed auxiliary identity.

Do not raise the timeout solely because one warning appears. Confirm recovery, then inspect warning
frequency, Dogecoin synchronization, CPU and storage pressure, RPC saturation, and correlation with
payout activity. Increase the setting modestly only when a healthy local daemon consistently needs
longer. A longer deadline can delay a fresh parent Litecoin job. The 500 ms default remains the
general recommendation; an operator-specific 1000 ms setting can be reasonable when measurements
support it.

Prometheus exposes the complete startup and refresh paths, including attempts that time out or are
cancelled:

- `miningcore_auxiliary_template_rpc_duration_seconds` records `createauxblock` duration by parent,
  auxiliary pool, `startup`/`refresh` phase and bounded outcome. Its `_count` series is the attempt
  count.
- `miningcore_auxiliary_template_fallback_total` counts entries into degraded cached-template
  operation by parent/auxiliary pair.
- `miningcore_auxiliary_template_available` is `1` when an installed job has a usable auxiliary
  template and `0` when no combined job can be constructed.
- `miningcore_auxiliary_template_degraded` is `1` while the parent uses a cached template from the
  named auxiliary pool; otherwise it is `0`.

Accounting metrics are bounded by configured pool IDs and fixed outcome/role values; no miner
address or per-share UUID is a label:

- `miningcore_share_accounting_batches_total{outcome}` distinguishes inserted groups from
  authenticated `replay_suppressed` groups.
- `miningcore_share_accounting_projections_total{pool,role,outcome}` distinguishes parent,
  auxiliary and direct single-chain projections.
- `miningcore_pps_share_credits_total{pool,outcome}` counts PPS liabilities and suppressed replays.
- `miningcore_pps_liability_coin_total{pool}` accumulates the exact 24-decimal calculated liability
  before the 12-decimal balance boundary.
- `miningcore_merged_mining_attribution_rejections_total{pool,aux_pool,reason}` counts missing,
  invalid and temporarily unverifiable auxiliary payout attribution.

Separate parent-pool labels prevent a healthy parent from clearing another parent's degraded state
when two pure SOLO/SOLO pairs reference the same auxiliary pool. For pooled or mixed pairs,
see [Moving from a shared pooled DOGE ID](#moving-from-a-shared-pooled-doge-id).
Separate phase labels keep ten-second startup probes
out of recurring timeout analysis. Histogram buckets straddle the 500 ms default and extend through
the ten-second startup deadline.

State gauges are reasserted on each auxiliary poll refresh so a
transient telemetry processing failure self-heals, while the fallback counter increments only on a
new degraded episode. After an active merged job exists, parent stream events that merely reuse its
cached auxiliary template do not reassert the gauges; the next configured `blockRefreshInterval`
poll does. A missing or nonpositive interval defaults to 1000 ms, while an explicitly configured
positive interval is respected.

The histogram remains bounded to ten label sets per configured parent/auxiliary pair (two phases by
five outcomes); each set exports the configured buckets plus `+Inf`, `_sum` and `_count`. For example,
the fraction of refresh attempts within 500 ms is:

```promql
sum by (pool, aux_pool) (rate(miningcore_auxiliary_template_rpc_duration_seconds_bucket{phase="refresh",le="0.5"}[5m]))
/
sum by (pool, aux_pool) (rate(miningcore_auxiliary_template_rpc_duration_seconds_count{phase="refresh"}[5m]))
```

Alert when `available` remains `0` beyond the expected daemon startup or synchronization grace
period. Use a Prometheus `for:` duration appropriate to the deployment so ordinary restarts do not
page operators. Also alert on a sustained degraded gauge, a new fallback episode, or continuing
timeout/transport-failure histogram counts. The ordinary
`miningcore_rpcrequest_execution_time` series remains useful for other RPC methods, but these
auxiliary-specific series are the authoritative view of failed and cancelled template attempts.
The credential-safe RPC diagnostic change preserves built-in method labels, including
`createauxblock` and `submitauxblock`. Batch calls use `method="batch"`; unknown/custom methods
use `method="other"` to avoid leaking configured data or creating unbounded label cardinality.

### Candidate ownership and deadlines

Merged share processing obtains a preparation lease before proof validation. Once local validation
finds an LTC or DOGE candidate, ownership transfers atomically to a manager operation that is
independent of the miner connection. Miner EOF, TCP reset or client cancellation cannot cancel
daemon delivery.

Submission and its attribution lookup share one manager-owned ten-second RPC deadline. Durable block
persistence is not covered by that deadline; it follows PostgreSQL timeouts, database retries and
recovery-journal write-through rules. A candidate Stratum request can therefore remain open for more
than ten seconds during storage failure. Stratum proxies should tolerate this rare candidate-only
delay. Database uniqueness makes a miner retry idempotent.

### Shutdown

During shutdown, the merged manager enters quiescing mode and:

1. Rejects new submissions before validation.
2. Waits for active validations to finish candidate handoff.
3. Observes abandoned request exceptions.
4. Drains every candidate operation.

Parent and auxiliary tasks own their complete submission, reconciliation and persistence paths.
Miningcore drains both before propagating an error, so failure on one chain cannot abandon an
accepted result from the other.

### Ambiguous submissions

Litecoin responses of JSON null, `inconclusive`, `duplicate` or `duplicate-inconclusive` are checked
with `getblock`. Malformed, missing, duplicate or null-ID parent batch responses are also ambiguous
after local proof validation. If neither inactivity nor a coinbase transaction can be established,
Miningcore persists an exact-hash `merged-parent-uncertain` row instead of discarding the candidate.

For either chain, transport ambiguity triggers `getblock` reconciliation and an uncertain marker if
the daemon remains unavailable. Explicit Dogecoin JSON-RPC errors are rejected without creating a
candidate. A resolved row is not orphaned solely because the wallet returns `gettransaction -5`
while its block cannot be proven inactive.

If active-chain checks remain unavailable for the uncertain block's lifetime, Miningcore emits one
administrative notification for that outage episode. A successful wallet response or definitive
active/inactive lookup clears the episode.

## Database migrations

### Moving from a shared pooled DOGE ID

Sharing a DOGE pool ID between LTC parents is supported **only if every parent and the
auxiliary use SOLO**: each winning block records its finder. A single parent with its own
auxiliary ID is unaffected. If any side is not SOLO, startup rejects the shared ID before
mining or payout processing. This is an intentional financial integrity safeguard, not a
restriction on the number of miners. A historical pooled DOGE row does not necessarily
identify which parent earned it. Switching the current scheme to SOLO does not prove that
historical rewards were SOLO. Parent-bound pooled attribution is a [separate design project](https://github.com/NINJAK1DD/miningcore/issues/325).

1. **Freeze the old routes.** Pause wallet submissions across all payout owners using
   the [wallet stop and reconciliation procedure](emergency-wallet-stop.md). Stop admission
   on all affected senders, drain in-flight recorders, and retain every journal. Record all
   original IDs, configurations, commissions, approved ledgers and the last accepted work.
   Do not restart a remote payout worker with a partial configuration.
2. **Preserve and reconcile.** Back up the entire database and private journals and verify a
   restore on an isolated host. Inventory shares, pending/quarantined blocks, outstanding PPS
   liabilities, unpaid balances, balance changes, historic payments and in-flight wallet
   batches for every affected ID. Compare recorded proof, finder, reward, daemon and wallet
   evidence. A sent but unacknowledged payment must not be sent again. Only drain rewards
   whose entitlement is independently established. Leave disputed amounts and the affected
   wallet on hold until an operator explicitly reconciles and records the result.
3. **Commission new work separately.** For example, route `ltc-east` to a new `doge-east`
   and `ltc-west` to a new `doge-west`. Retire the shared ID from new work; do not give
   its balance to either new ID. Create the required share partitions and commission each
   distinct parent/auxiliary pair as described below, on the same approved ledger used by
   the senders, recorders and payout owner. Keep historical rows under their original IDs:
   do not rename, copy, delete or divide them to make the new routes start.
4. **Verify before resuming payments.** With wallet submissions still paused, check route
   identity and finder attribution for each pair, verify per-miner credits against independent
   evidence, and reconcile opening/closing liabilities and payments with the backup. Retain
   the evidence and explicit approval before releasing the affected wallet. A successful
   startup validates today's configuration; it cannot detect an old ambiguous mapping that
   has been removed. On any mismatch, stop admission and keep the original ledger and
   journals intact. Do not roll back by restoring a pre-send database over later wallet sends.

### Pooled round cutover

When either side uses PROP or PPLNS, **drain the previous version before upgrading**.
PPLNSBF is not a supported LTC/DOGE merged-mining configuration.
Follow the [wallet safeguards and ordered cutover](upgrade-v0.4.0-rc.4.md#stage-and-cut-over).
Close miner ingress on every sender, prevent wallet sends and suspend allocation
and pruning. Finish in-flight submissions and flush recorders. Stop all writers
before backing up the ledger and journals and importing outstanding work offline.
Reconcile the shares and cutoffs for each unpaid round before letting the previous
payout writer finish classification and settlement with ingress and sends blocked.
Do not let it settle ambiguous work (including inverted sender timestamps or
an incomplete journal); keep payouts paused and escalate instead.

On the **pre-migration** database, repeat the following read-only check for the
actual PROP/PPLNS pool IDs. Wait for daemon maturity and normal settlement or
definitive orphan classification; this may take hours. A nonzero result on
either chain is **not ready for cutover**. Do not clear the result by editing rows.

```sql
SELECT poolid, status, count(*) FROM blocks
WHERE poolid IN ('ltc-pooled', 'doge-pooled')
  AND type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
  AND status IN ('pending','quarantined') GROUP BY poolid, status;
```

Once this returns no rows, stop all senders, receivers and
payout writers, recheck with writes stopped, take a verified backup and apply `add_merged_winning_share.sql`
to the existing shared database as the table owner (`psql -X -v ON_ERROR_STOP=1`).
Use the migration from the same release; a fresh `createdb.sql` needs no replay.
Upgrade all participants before resuming. Inventory unpaid legacy rows for the
affected pool IDs (substitute your actual IDs):

```sql
SELECT id, poolid, type, blockheight, created, status
FROM blocks
WHERE poolid IN ('ltc-pooled', 'doge-pooled') AND status IN ('pending','quarantined')
  AND type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
  AND winningaccountingid IS NULL
ORDER BY poolid, created, id;
```

New candidates reference their winning accounting UUID without creating a
second share. Settlement needs that exact projection in the right pool, for
the recorded miner, role, height and proof time. Later-height shares are not
scored, consumed or pruned even if their sender clock is behind. If the share
has not arrived, restore the original accounting envelope through the normal
recorder recovery procedure. A legacy candidate without the reference remains
held even after daemon confirmation: its old response timestamp is not proof.
Unbound pending or quarantined legacy rows prevent pooled merged startup; restoring
a share alone cannot supply their missing reference. If already migrated, keep
writers stopped. Return to the verified pre-cutover backup and previous version
for the drain **only if no subsequent mining, ledger or wallet activity would be
lost or replayed**. Otherwise preserve both histories and reconcile offline.
Conflicting height and timestamp order also holds rewards: inspect both block
IDs and active-chain evidence. Only a genuine orphan classification removes
that candidate from the ordering check; a reminder is not permission to pay.
If both blocks are valid, the hold has no automatic release. Keep pooled payouts
paused and preserve the original sender journals, winning shares and chain
evidence for offline reconciliation. Require NTP on every sender; use a maximum
pairwise skew of one second (within 500 ms of a common UTC reference on each
host). Monitor the offset and stop pooled intake if synchronization is lost or
that limit is exceeded. Even smaller offsets can invert closely spaced wins.

Before submission the sender commits the complete winning accounting group,
any PPS liability and the PROP/PPLNS reservation(s) together. The relay is
not the only copy. A retry or late frame cannot pay for the same proof again.
If admission fails, neither a PPS side nor a shared-reward side submits.
The financial alert names the pool, height and hash. A database outage can
therefore forfeit a found block. The ten-second admission ceiling bounds
waiting; even a successful wait adds latency. Keep the sender's verified
database path close and monitor timeouts. SOLO/SOLO does not use this gate.

After sender loss an outcome journal might not exist. Keep the reservation:
the payout writer can reconcile the recorded hash, height and (for DOGE) parent
header independently. If the original hash is unknown, it requires a different
active block at the exact same height, checked by hash and at the configured
maturity depth, to orphan the reservation. Absence, time elapsed, an immature
replacement or an active DOGE block without parent proof is not sufficient.
Recording an ambiguous submission reply does not shorten this wait. The DOGE
parent header must be a JSON string containing exactly 160 hex characters;
a numeric JSON token, even with 160 digits, is not proof.
This recovers accounting; it does not rebroadcast an unsubmitted block. If an
outcome journal exists, use normal recovery. An unpaid accepted block that
leaves the active chain before maturity is an ordinary reorg: its shares roll
forward, and replaying its old acceptance does not reopen it. A truncated or
non-hex DOGE parent header does not prove a competing win. A definitive sender
rejection conflicting with acceptance, a positive outcome contradicting an
orphaned reservation, or a conflicting verified parent at maturity is different:
the row is quarantined. An already allocated round retains its paid boundary.
New wallet batches for the affected currency pool are refused even on a separate
payout process; other pools remain independent. A batch already admitted cannot
be recalled. Keep payouts paused, compare the exact proofs on synchronized nodes, then audit
all later allocations and wallet history before any manual reconciliation.
This hold also applies when an older winner is first discovered after a later
round has paid, even if sender clock skew reverses their timestamp order. Its
quarantine records the original evidence and the settled row ID. This includes ordinary custodial
rounds in an LTC or DOGE pool even when neither block is a merged reward;
direct coinbase payouts do not draw from that share history.

The wallet checks **pending** evidence before classification, including during
a daemon outage. A lower or equal height, or an earlier or equal observation
time, can already contradict a paid boundary. This also fences plain LTC/DOGE
SOLO pools: unstamped ordinary records do not prove which scheme consumed
that work. Today's configuration is not historical evidence. A confirmed
ordinary SOLO allocation with a recorded policy or a paid merged round with
a recorded standalone SOLO entitlement is independent at other heights;
same-height disputes and explicit conflict markers still hold. A normal later
height with a later time does not block admission. If recording overlaps the
batch decision, the writer defers that attempt and checks again next cycle.
A genuinely orphaned, never-paid row no longer imposes an ordering hold.

**Changing to SOLO is not reconciliation.** An ordinary or merged late win
that conflicts with paid shared or unknown history remains held even when
the daemon confirms it after a restart. The writer checks before allocation
and again at commit. A confirmed conflict is quarantined with the original
evidence and the paid row ID; neither finder credit nor a fee is posted.
Treat a missing entitlement column, NULL, or false as unknown or shared,
never as standalone SOLO. Do not set a flag by hand to bypass a hold.
For ordinary candidates, check the [original reward terms](database.md#ordinary-reward-cutover)
before switching schemes. The payout writer orders LTC/DOGE by height, even
under SOLO or PPS. If intake forces a rollback, later wins in that pool wait
until the next classification pass.

An insertion can briefly wait for the admission decision. The LTC/DOGE
writer caps caller-side lock waits at 1.5 seconds and individual statements
at 3 seconds, preserving tighter session limits. Inside the existing
`begin_batch` function, PostgreSQL uses the function's own 2-second lock
timeout. These are not end-to-end deadlines. A PostgreSQL admission timeout defers the
batch without a wallet call. Inspect lock contention and long transactions
if this repeats; do not retry an uncertain wallet send.

Before upgrading
from an intermediate build, inspect quarantines and pending replacement evidence on the payout database:

```sql
SELECT poolid, id, blockheight, created, type FROM blocks
WHERE (status = 'quarantined' AND type IS DISTINCT FROM 'bitcoin-coinbase-direct')
   OR (status = 'pending' AND position(':replaced-by:' in transactionconfirmationdata) > 0
       AND type IN ('auxpow','auxpow-claim','merged-parent','merged-parent-uncertain'));
```

An unaffected SOLO/SOLO pool should have none. Scope the results to the intended
pool IDs. Old ordinary quarantines can still block a wallet even if they predate
merged mining: the first merged timestamp is not evidence that no shared work was
consumed. Keep all payout writers paused and preserve the original database,
receipts and previous reconciliation records. For each disputed row verify the
canonical proof, competing heights, prior round boundaries, per-miner credits,
fees and payments against a restored copy. Only a proven non-winning candidate
with no allocation may be adjudicated orphaned by the responsible administrator
under a reviewed repair plan. Preserve the row and its evidence. For an actual
winner or uncertain attribution there is no generic status edit: reconcile the
ledger under independent review first. Repeat the inventory and verify the
affected wallet on the restored copy before authorising production resumption.
Investigate returned rows;
do not clear them to re-enable payouts. A pending replacement is rechecked against the
original candidate and the mature active block at that height. Missing, mismatched or
immature evidence leaves it pending; the stored marker is not a wallet transaction ID.
If neither verified chain evidence nor an intact journal resolves the hold,
leave payouts for that pool stopped and escalate
to the pool operator responsible for funds and the maintainer for a documented
reconciliation decision. There is no automatic bypass. Do not invent a UUID,
alter timestamps, delete evidence or mark a row paid to unblock later rounds.

**Route matching, including SOLO/SOLO.** On every sender, recorder and payout
owner, including a payout-only host, enable the same LTC `mergedMining` route.
Match `auxPoolId`, `routeRevision` and `requireAuxAddress` as well as both pools'
[reward terms](share-relays.md#commissioning-custodial-reward-terms). Verify
isolated parent and auxiliary wins before taking traffic.

**Pooled ledger approval (including paused mining).** After schema and partition
changes and before activation, run the following read-only command using the
payout host's independently verified database configuration, with the intended
runtime role and search path. It prints a fingerprint and does not start services.

```console
./Miningcore -c /etc/miningcore/config.json --inspect-merged-ledger
```

Set `persistence.postgres.mergedMiningLedger` to that exact value on each pooled
merged relay sender (including a payout owner), receiver, offline importer and
any pooled node without a local payout binding. This includes a standalone node
with local `paymentProcessing.paused: true`, even without relays. A database
wallet-admission pause alone leaves an active local processor bound.
Compare against the payout host; never
approve a new value merely because the sender reports a mismatch. Both hosts
must identify the same server endpoint, database, schema, tables and share
partition layout. Use the same verified TCP backend address or resolved Unix
socket directory; a TCP proxy terminating in a Unix socket is not sufficient.
A PostgreSQL restart, failover or layout change can invalidate approval. Stop
pooled intake, reconcile any journals and open rounds against the authoritative
ledger, inspect there again, and restart the senders with the reviewed value.
Missing or mismatched approval refuses the work; copying the database or
redirecting the sender does not transfer approval. Live SOLO/SOLO mining needs no new setting.

**Commission each pooled pair on the payout database before upgrading any writer.**
Stop senders, receivers and payouts; reconcile the old journals, commissions and
open rounds first. Every merged deployment upgrading past RC.3 (including pure SOLO)
needs `add_merged_solo_entitlement.sql` before restarting. No pooled route registration
is needed for pure SOLO. **Before a SOLO/SOLO upgrade**, use the same
[ordered cutover](upgrade-v0.4.0-rc.4.md#ordered-cutover): stop all writers before
offline journal recovery. Only after reconciliation may the previous version
settle verified rounds with ingress and wallet sends blocked.
Check the original ledger for both pool IDs (substitute your actual IDs):

```sql
SELECT poolid,id,blockheight,type,status FROM blocks
WHERE poolid IN ('ltc-solo','doge-solo') AND status IN ('pending','quarantined')
  AND type IN ('merged-parent','merged-parent-uncertain','auxpow','auxpow-claim')
ORDER BY poolid,id;
```

Wait for pending rows to confirm or orphan; investigate quarantines against original evidence.
Do not cut over until this returns no rows. Stop all old writers, back up, then migrate.
Startup refuses unentitled open SOLO rows. If one appears while running, its confirmation stays
held with a per-row alert; progress and definitive orphan classification can continue, but the
next normal start will refuse while it remains open. Never stamp historical rows from current config.

Never run old and new financial writers together. The fingerprint
identifies tables, not beneficiaries. As a separate trusted DBA, install
[`create-merged-route-control.sql`](../scripts/ops/create-merged-route-control.sql)
once on that ledger with `psql -X -v ON_ERROR_STOP=1`. In the **same session**
first set `miningcore.route_runtime_roles` to a JSON array of every actual runtime
login, for example `SET miningcore.route_runtime_roles = '["miningcore"]';`, then
use `\i /absolute/path/to/create-merged-route-control.sql`. A named or inherited
write grant, including column grants, or access to the DBA role aborts provisioning.
Review default grants too. The installer deliberately refuses
an existing control schema. For a previous installation on the **same ledger**, run
[`upgrade-merged-route-control-v2.sql`](../scripts/ops/upgrade-merged-route-control-v2.sql)
instead, as its original DBA owner, with the same psql options. For both install
and upgrade, set `miningcore.route_runtime_roles` to the complete JSON login
array in the same session before including the selected script. The upgrade
calls the installer and enforces the same permission checks. This preserves existing
commissions, round policies and historical approvals. Review every pending round it
lists against original evidence; absent a proven policy, leave it held. Do not
reconstruct historical policy from the current configuration. Apply the function
grants below to existing runtime roles too. For a new installation register the independently verified mapping.
For example, replace the shares schema, pool IDs, schemes, policy and runtime
role below with the deployment's actual values:

```sql
BEGIN;
INSERT INTO miningcore_route_control.routes
  (shares_root,parent,auxiliary,revision,require_aux_address,parent_scheme,auxiliary_scheme)
VALUES ('public.shares'::regclass,'ltc','doge',1,true,'PPS','PROP');
GRANT USAGE ON SCHEMA miningcore_route_control TO miningcore;
GRANT EXECUTE ON FUNCTION miningcore_route_control.verify_v1(oid,text,text,integer,boolean,text,text),
  miningcore_route_control.ready_v2(oid,oid),
  miningcore_route_control.captured_v3(oid,oid,bigint,text,boolean),
  miningcore_route_control.pps_retention_v2(oid,oid,text),
  miningcore_route_control.uncommissioned_v1(oid,text,text),
  miningcore_route_control.settlement_v1(oid,oid,bigint,text,text),
  miningcore_route_control.historical_v1(oid,text,text) TO miningcore;
COMMIT;
```

Grant runtime logins neither table writes nor ownership of the control schema.
Independent ledgers share only a read-only registration lookup. To commission
an additional schema, stop affected writers, select its trusted search path,
set the runtime login list and `SET miningcore.upgrade_routes='attach-v3';` in
a fresh DBA session before running the installer. Close that session afterwards.
Never use attach mode to clear a changed identity or to adopt a restored copy.

Run the installer with the intended trusted ledger schema first on the DBA search
path. It installs an insert trigger on that ledger's blocks table: a commissioned
round keeps its original route and schemes even after a worker restarts. A stale
payout worker, a changed commission, or a pre-existing round without the required
binding must not allocate balances or consume shares. Keep payouts stopped while
reconciling these cases; do not reinsert a block to manufacture a binding.
SOLO/SOLO needs no registration. A positive commission conflict pauses that pair.
A connection outage does not reverse a known conflict or prevent an otherwise
eligible SOLO miner submitting a found block. The recorder still checks the
policy before writing, including offline replay of a journalled SOLO result.
Loss of the payout lease alone is not a commission conflict. Payouts remain
fenced; a combined host that never had an approved ledger preserves its SOLO
receipts as unverified, for manual reconciliation rather than automatic import.
Neither replay nor settlement can turn that SOLO reward into PPS.
PPS retention checks the installed policy inside its deletion transaction.
Non-PPS commissions and unresolved merged rounds without a proven PPS policy retain their shares.

A logical restore can change relation OIDs. Do not reinstall route control or
delete its binding to clear a hold. Stop all writers; compare the source and
restored shares, blocks, commissions, captured rounds and historical receipts.
Using a trusted DBA transaction, remap only the independently verified original
shares/blocks OIDs in `routes`, `rounds` (including its composite policy),
`historical_receipts` (including its composite policy) and finally `binding_v2`.
Verify the enabled capture trigger on the restored blocks table and check
`ready_v2('shares'::regclass,'blocks'::regclass)` before restarting. If original
round identity or policy cannot be established, leave payouts stopped.
Never change commissions while miners, recovery or payout workers are running.

Route verification uses PostgreSQL row share locks through commit, including
across simultaneous recorders. Monitor MultiXact age (`mxid_age(relminmxid)`
on the route table), autovacuum and lock waits during soak.

An intact refused-relay journal predating route stamps cannot prove its own
route. Preserve the journal and anchor. A trusted DBA must independently match
the beneficiary, accounting ID, original ledger, auxiliary policy and revision
to contemporaneous records. Only then approve the individual record in
`miningcore_route_control.historical_receipts`: use the shares OID, original
`merged:<fingerprint>`, uppercase SHA-256 of the UTF-8 JSON record excluding
its line terminator, and the complete verified route row. Recovery requires that
exact policy to be commissioned on that ledger; a changed mapping is not approval.
Without that evidence leave the receipt held. Ordinary Bitcoin/Pearl legacy
receipts do not require this approval.
Use the same positive `mergedMining.routeRevision` (default 1), pool IDs,
`requireAuxAddress` and payout schemes on all hosts. A parent-only receipt is
valid only when the auxiliary is SOLO **and** its address is optional. Writers
verify and lock the matching database row through the share, winner reservation
or PPS commit. Missing approval stops intake; a sender cannot register itself.
For a route change, stop all writers, settle or reconcile old work, increment the
revision on the administrator's row and in each config, and recheck before resuming.
Never edit a journal's route to make an old receipt pass.
Pooled senders probe the approved ledger on refresh, when issuing a job and on cached-job submissions
(five-second cache). A failed check pauses the pair and raises a financial alert.
Submissions refused for this reason do not count as invalid shares or toward a
miner ban. No new job is sent to subscribing or retargeted miners during a pause.
If the miner already received a difficulty change without its matching job, it
must reconnect; this is not an invalid share.
A routine notification reports recovery when the same approval verifies. The server start time is
deliberately part of the approval: a restarted physical copy can retain catalog IDs.
Ordinary merged work, including PPS credits, is checked again in the recording
transaction. Supply the reviewed fingerprint to offline recovery for legacy
paired shares and unstamped single accounting shares (including PROP/PPLNS work when a Litecoin miner supplies no DOGE address).
Private pooled block-only records marked as requiring the merged ledger still require
its verified fingerprint. An unmarked legacy block-only record does not establish whether the pair was
SOLO/SOLO or PPS. If it has no original route or winning-share evidence, offline recovery refuses
the entire new import before inserting rows, even with a matching ledger fingerprint.
Import and drain those journals on the previous release **before** cutover. If discovered after
cutover, preserve the journal and both histories for offline reconciliation; do not downgrade a
live writer, replay a wallet send or add an entitlement marker by hand.
New private journals explicitly identifying a pure SOLO/SOLO block outcome need
no pooled approval. New pooled split-sender records identify the originating
ledger: another deployment's valid approval cannot import them. After a
legitimate restart, independently verify lineage and outstanding obligations on
the original payout database before using the documented
`--rebind-recovery-ledger inspect` procedure. Inspection does not create an import marker.
An exact pending reservation and its winning share can survive restart; conflicting or allocated
rows must be reconciled separately. Never rebind to make a copy pass.
Upgrade relay receivers before resuming pooled senders: ledger-bound frames cannot be processed
by an old receiver, and legacy frames cannot authorize accounting on a configured pooled merged topic.
Both relay endpoints verify their approval before startup. A payout-owning sender also checks
the active payout lease before issuing work and derives its outgoing identity from that lease.
Ordinary bound work must have an accounting ID; only a validated block-only outcome may
omit it. If a valid receipt arrives with another ledger's fingerprint, the receiver writes
it to `receipts.relay-<sender fingerprint>` in an inbox next to the local journal
(`<shareRecoveryFile>.relay-inbox-<endpoint hash>`). The old
`<shareRecoveryFile>.relay-<sender fingerprint>` filenames still require their original anchors.
Database approval is not route approval: an older bound frame with no route
revision is held, not silently assigned today's policy. The nested pool must match the commissioned
parent’s auxiliary. A mismatched but otherwise valid receipt goes to a separate
`route-held.relay-<fingerprint>` file. No credit is posted, and normal import refuses
it. Stop the affected sender and settlements, preserve both configurations, receipts
and anchors, and establish the correct pool and any existing credit before reconciliation.
Do not edit pool IDs, strip markers or replay disputed work as a fresh share.
Each origin has a separate lock, terminal anchor and import state. On the financial
alert, pause affected senders and payouts and stop the receiver. Preserve all journals
and the recovery state directory. For each origin, use an offline profile on the receiver
host with **that journal's exact absolute path** as `shareRecoveryFile`, the original
`shareRecoveryStateDirectory`, and the independently verified origin database and
approval. Run `Miningcore -c offline.json -rs /exact/path/to/that-journal`; check
the manifest, shares and credits there before resuming settlement. Do not concatenate
files, rebind foreign work to the receiver, or change its path to bypass its terminal
anchor. Alerts repeat at most once per topic per five minutes.

Each receiving `shareRelays[]` endpoint has its own `recoveryMaxOrigins` (default 16,
range 1–256) and `recoveryMaxMiB` (default 64, range 1–4096). Each distinct
origin/hold type consumes one slot. Retained archives count toward inbox bytes and
ownership files still occupy slots. Keep additional disk space for anchors and filesystem
overhead. When a batch would exceed either limit, the receiver reports used slots and
bytes and writes `admission.paused` in that endpoint’s inbox. This pauses **only
retention of refused frames**. Correctly bound work from that same sender and
other endpoints continues through normal validation. A valid known-parent receipt
naming a removed auxiliary is held as disputed evidence, not posted to a new pool.
The retention pause survives restart. Refused frames not retained during a pause or dropped by PUB/SUB
are **not** recoverable from that inbox. Compare sender evidence; use a local authoritative
recorder if every acknowledged ordinary share must be durable. After reconciliation,
with sender and receiver stopped, back up the complete inbox and state directory,
verify recovered manifests and balances, and free capacity or raise the limit. Only
then remove the pause marker and restart. Never remove an active ownership file or
an unimported journal to make room.

A second custodial reward at an already credited height is quarantined even under SOLO.
This includes ordinary replacements, legacy NULL and `bitcoin-direct` records
for one proof, and different hashes at the same height after a reorganisation.
Both block histories are retained and new wallet batches for the affected pool are held.
An earlier orphan that was never credited does not prevent paying its genuine replacement.
Before changing terms, run the [ordinary reward inventory](database.md#ordinary-reward-cutover)
even if this report is empty. Both sides of a merged win bind the full parent and
auxiliary reward policies. Even with the same route revision, changing a fee,
window or finder bonus on either side can hold both pools. For a shared SOLO
auxiliary keep every original parent configured until its wins have drained.
Receivers reject mismatched reward terms. If a foreign stamp is already
pending, that row cannot progress or be orphaned automatically. An earlier
independent ordinary SOLO win may still settle, but cleanup preserves historical
shares and wallet admission remains blocked. A concurrent import during cleanup
rolls the allocation back. Stop the inconsistent sender and reconcile both
sides before restart.
A verified ordinary SOLO allocation, like a
recorded independent merged SOLO win, exempts only a different height.
Before upgrading or disabling merged mining, check for existing conflicting heights
on the affected custodial pool IDs. This read-only report includes ordinary replacements:

```sql
SELECT b.poolid, b.blockheight, b.id AS unresolved_row, c.id AS credited_row
FROM blocks b JOIN blocks c ON c.poolid=b.poolid AND c.id<>b.id
WHERE b.status IN ('pending','quarantined')
  AND (c.blockheight=b.blockheight OR
       ((c.blockheight>b.blockheight OR c.created>=b.created) AND
        CASE WHEN c.type IN ('auxpow','auxpow-claim','merged-parent','merged-parent-uncertain')
             THEN (to_jsonb(c)->>'mergedsoloentitlement')::boolean IS NOT TRUE
             ELSE (c.status='confirmed' AND (to_jsonb(c)->>'ordinaryrewardpolicy') ~ '^ordinary-v[12]:SOLO:[0-9A-F]{64}$') IS NOT TRUE END))
  AND (c.status='confirmed' OR (c.status='quarantined' AND
       (starts_with(c.transactionconfirmationdata,'merged-conflict:allocated:') OR
        starts_with(c.transactionconfirmationdata,'merged-conflict:{"previousStatus":"confirmed",'))))
  AND 'bitcoin-coinbase-direct' IS DISTINCT FROM b.type AND 'bitcoin-coinbase-direct' IS DISTINCT FROM c.type;
```

Also check standalone conflict markers, including ordinary relay holds which
do not require another paid row. Apply both queries to BTC and BCH too:

```sql
SELECT poolid, blockheight, id FROM blocks
WHERE status IN ('pending','quarantined')
  AND type IS DISTINCT FROM 'bitcoin-coinbase-direct'
  AND starts_with(transactionconfirmationdata, 'merged-conflict:');
```

Expect no rows. If any appear, keep the wallet paused and reconcile the block and
balance histories; the report alone is not authority to delete or recredit either row.

If an old SOLO claim contains a malformed stored header, preserve it for manual
reconciliation; do not manufacture a replacement proof to clear the hold.

### Required scripts

For an existing PostgreSQL database, stop Miningcore block writers and payout managers or schedule a
maintenance window. Follow the canonical
[database upgrade procedure](database.md#upgrade-an-existing-database) and the
[RC.1 migration matrix](upgrade-v0.4.0-rc.1.md#database-migration-matrix).
These are existing prerequisites, not three new migrations required for every upgrade:

- `add_auxpow_block_idempotency.sql`
- `add_payout_manager_ownership.sql`
- `add_share_accounting.sql`

Do not run release migrations through the active `/opt/miningcore` symlink, which still identifies
the old release at this point. The database runbook is the sole copy-paste migration procedure and
also covers source-build paths, backup validation, activation ordering, and rollback boundaries.

The accounting migration is required for any pooled merged participant, including
PPS, PROP or PPLNS. A complete v0.3.0 accounting schema needs only the
standalone `add_pps_arithmetic_version.sql` for RC.1, even when retaining version 0.
First satisfy the [standalone ownership precondition](pps-arithmetic-migration.md#standalone-ownership-precondition);
older grant-only deployments need explicit ownership reconciliation.
An unchanged SOLO/SOLO topology retains its established one-share wire/database
record and needs no new SQL solely for RC.1 when its v0.3.0 prerequisites are installed.
For RC.2 that statement covers share accounting only. The wallet payout
manager still needs [database-wide wallet control](upgrade-v0.4.0-rc.2.md#database-preparation)
even for SOLO/SOLO. Coordinate all writers and payout managers on the shared database.

The ownership migration was already required before v0.3.0 for every payment-processing cluster,
including clusters without merged mining. It is also required for recorder/recovery-only deployments
that use the `-rs` importer.

### Migration guarantees

All migrations are transactional, so failed validation or index creation rolls back the changes.
The AuxPoW migration uses regular `CREATE INDEX` within its transaction. It resolves the schema of
the active `blocks` relation before dropping obsolete indexes, detects legacy uncertain or duplicate
merged-mining rows, and stops for manual review rather than selecting a claimant. It then recreates
the three required partial indexes.

The ownership migration adds the durable single-manager token, idempotent payment-batch ledger and
recovery-file import manifest. Schema preflight resolves the unqualified `blocks` relation selected
by the application role's active `search_path`; unrelated same-named indexes cannot satisfy it.

The share-accounting migration adds a unique `(poolid, accountingid)` projection identity, a
correlated-group manifest, the immutable PPS credit journal and a locked precision-remainder table.
Startup verifies column types/nullability, exact primary/foreign keys, checks, and the partial unique
index. A same-named but structurally different object does not satisfy preflight.

Every merged-mining sender, direct recorder, relay receiver/recorder and database-connected payout
node refuses to continue when the required schema is absent or malformed.

## Relay and payout ownership

### Relay database boundary

Every merged-mining relay sender needs access to the shared PostgreSQL database and merged-mining
block indexes. It persists financially significant block-only records synchronously. ZeroMQ carries
the one paired ordinary-accounting envelope, whose projections keep the sender timestamp. The
receiver commits the pair and PPS liability.

Upgrade and migrate every relay receiver before upgrading senders, then stop old senders before
enabling pooled merged mining or PPS. The accounting envelope uses a new wire-format discriminator;
an old receiver drops it as unsupported, while a new receiver rejects accounting fields carried in
a legacy frame. This fail-closed behavior prevents a partial pair but means a mixed-version rollout
can intentionally lose shares if the order is ignored. A database-free relay sender remains
supported for non-merged, non-PPS pools.

### Payout ownership

The central receiver/recorder can be the sole reconciliation and payout owner, so senders need not
run a payout manager. Alternatively, one relay sender with payment processing explicitly enabled can
own it.

A database advisory lock rejects a second healthy manager. A durable ownership row also prevents
replacement after the lock session or process is lost. Miningcore clears ownership automatically
only after payout execution stops with no active or unknown wallet submission.

Cancellation, transport loss, malformed success, wallet success without a transaction ID,
post-submission persistence failure and shutdown timeout all retain the marker and stop payout
processing. Conclusive validation and configuration failures before submission release the active
operation normally. Alephium sweeps apply the same rule to every result; null entries and blank IDs
are financially uncertain.

Before manual recovery, prove the old process is dead, reconcile daemon wallet history and follow the
[guarded payout-manager ownership procedure](database.md#recover-payout-manager-ownership-safely).
Automatic or hot-standby failover is unsupported. Pending blocks remain locked through terminal
transition and balance credit, and known wallet transaction IDs enter the idempotent batch ledger
before balance resets commit.

## Failure and durability boundary

### Ordinary shares and block candidates

ZeroMQ PUB/SUB is not an acknowledged durable queue. A disconnect can lose an entire in-flight
ordinary accounting envelope, but cannot commit only one projection. For a pooled winning proof,
both projections and any PPS liability are already in the shared ledger before submission;
later relay delivery is an accounting replay. For new DOGE wins the accounting UUID also
commits to the exact parent header, which the payout writer verifies again at maturity.

After admission, a recognised retryable database failure persisting the submission outcome uses the write-through recovery journal and can continue
once the candidate is safe. An unexpected database or application failure also attempts the journal,
then stops the cluster because the accounting pipeline is no longer trusted. If both targets fail,
Miningcore marks the shared process failed, stops sibling pools and exits non-zero.

### Shutdown persistence

Miningcore has a 45-second Generic Host shutdown budget. Candidate quiescence begins directly from
`ApplicationStopping`, before Kestrel can consume that shared budget. During quiescence, candidate
persistence skips normal 2/4/8-second retry delays, gives the active PostgreSQL operation five
seconds, then force-flushes the recovery journal without inheriting miner or host cancellation.

A late PostgreSQL completion can overlap journal replay. Each synchronous block-only type must
therefore have a stable identity backed by a unique index and matching repository `ON CONFLICT`
rule. The direct path currently permits only:

- `auxpow`
- `auxpow-claim`
- `merged-parent`
- `merged-parent-uncertain`

Miningcore rejects undeclared future types before database submission. The hosted recorder,
`ShareRecorder` and `IBlockCandidateRecorder` resolve to one singleton, and journal writes are also
serialized by canonical recovery filename.

### Process and deployment behavior

Fatal startup, candidate durability failure, payout uncertainty and payout-ownership loss mark the
process failed before stopping. Any exception escaping shutdown, including host timeout, also returns
non-zero; a timely deliberate stop remains successful.

The supervisor must allow more than 45 seconds before forced termination. The supplied systemd unit
uses 90 seconds and `Restart=on-failure`. All participating nodes must use the intended shared
database, with exactly one reconciliation and payout owner.

Physical relay-path validation is required only when production uses share relay. It is not a gate
for a direct single-node deployment.

## Pre-production validation

The automated suite covers:

- AuxPoW layout, password parsing and old/new relay compatibility;
- bounded recovery hashing and independent task draining;
- Alephium sweep identities and manager-level reorganisations; and
- correlated parent/auxiliary projections, independent payout vectors, PPS idempotency and accepted
  auxiliary candidates without duplicate publication.

CI also launches PostgreSQL 17 to verify exact indexes and PPS ledger contracts under custom
schemas, reject mutated constraints, expressions, order and predicates, and include delayed direct
and relay winning shares in effort. Checksum-pinned Litecoin Core 0.21.5.5 and Dogecoin Core 1.14.9
regtest processes mine rewards through maturity; all four supported schemes and a mixed pairing
then create balances from that daemon evidence.

Live results for the reference Windows/WSL regtest environment are tracked in
[merged-mining-regtest-validation.md](merged-mining-regtest-validation.md). Items marked outstanding
there remain deployment gates rather than being implied by the automated suite.

Before enabling mainnet traffic, run a daemon-backed regtest with real `litecoind` and `dogecoind`
processes:

1. Create and fund/mature regtest wallets on both nodes, then configure distinct enabled LTC and
   DOGE pools. Exercise SOLO, PPS, PROP, PPLNS and at least one mixed pairing.
2. Connect a Scrypt miner only to the LTC Stratum port using
   `d=<difficulty>;doge=<address>`.
3. Advance only the Dogecoin tip and confirm Miningcore broadcasts a fresh combined job without
   waiting for the Litecoin tip to change.
4. Submit an auxiliary-only solution. Confirm `submitauxblock` accepts it, attribution matches the
   active block's `auxpow.parentblock`, one pending DOGE row is created, and exactly one correlated
   DOGE projection is inserted.
5. Interrupt Dogecoin RPC before the `submitauxblock` response arrives. Confirm the uncertain row
   records the submitted parent header, survives, and resolves only when the active block's
   `auxpow.parentblock` matches.
6. Mature the DOGE coinbase and confirm the normal DOGE classifier credits the correct beneficiary.
   For PPS, confirm the balance existed before maturity and did not change because of maturity.
7. Repeat with a parent-only solution and a solution meeting both targets; confirm LTC and DOGE
   submissions run independently.
8. Trigger a same-height Dogecoin template refresh and confirm a clean Stratum job without a false
   chain-height notification.
9. Repeat with Litecoin MWEB enabled and a normal transaction-bearing parent template.
10. Submit two parent proofs for one DOGE child template and confirm only the proof matching the
    accepted `auxpow.parentblock` is credited.
11. Reorg a DOGE AuxPoW block out of the active chain and confirm `confirmations = -1` rows do not
    finalize or receive wallet-index grace.
12. Trigger a height-decreasing Litecoin reorganisation and confirm the fresh lower template
    replaces the old job when `previousblockhash` changes.
13. If production uses relays, exercise relay disconnect/reconnect and PostgreSQL duplicate
    insertion. On the final receiver, run
    `bash scripts/regtest/validate-physical-relay.sh RELAY_HOST RELAY_PORT POOL_ID SENDER_SOURCE`
    with PostgreSQL environment variables set, then submit through the physical sender. The script
    verifies both TCP reachability and end-to-end ordinary-share persistence.

The cumulative `add_share_accounting.sql` includes `add_pps_arithmetic_version.sql`; see the [PPS arithmetic rollout](pps-arithmetic-migration.md).
