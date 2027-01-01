# Share relays

Share relay separates public Stratum servers from a central recorder. It is an advanced deployment
model: most pools should run Miningcore and PostgreSQL on one protected Linux host unless load or
network placement requires separate roles.

The repository includes a complete, CI-validated
[Bitcoin sender/recorder example pair](../examples/README.md#distributed-recorder-layout). Read this
guide before populating or deploying those files.

## Roles

- A **relay sender** accepts miners and publishes validated ordinary shares through `shareRelay`.
  Correlated merged-mining projections travel as one envelope, never two independent messages.
  A sender with PPS pools also runs a local recorder for PPS envelopes; other ordinary shares
  remain the receiver's responsibility.
- A **receiver/recorder** subscribes through `shareRelays`, writes ordinary shares to PostgreSQL and
  is normally the only payout/reconciliation owner.
- A direct node can also subscribe to senders. When `shareRelays` is configured, internal Stratum
  defaults to disabled; set `enableInternalStratum: true` on a pool only when that receiver should
  also accept miners itself.

Only one process may own payouts for a database/pool set. A non-merged relay sender can be
database-free when **cluster** payment processing is disabled there and no enabled pool uses PPS. A Litecoin–Dogecoin merged-mining sender
must have PostgreSQL because financially significant parent and auxiliary candidates are persisted
synchronously on the submitting node; see the [merged-mining guide](merged-mining-litecoin-dogecoin.md).

### Commissioning custodial reward terms

For BTC, BCH, LTC and DOGE, distinguish **who pays** from **which terms the
miner earned**. On a database-free Bitcoin edge use the following split:

| Setting | Sender | Payout owner |
|---|---|---|
| Root `paymentProcessing.enabled` | `false` | `true` |
| Pool `paymentProcessing.enabled` | `true` | `true` |
| Pool ID, coin, address, scheme, recipients, percentages and window settings | Same as owner | Commissioned terms |
| Bitcoin `soloCoinbasePayout` | `false` | `false` |

Pool enablement records economic terms; it does not start a wallet on an edge
with root processing off. A mining-only edge cannot supply a payable candidate.
PUB/SUB has no settings handshake: compare the effective configuration on
**every** publisher and subscriber before admission. Upgrade both ends together
with writers stopped and follow the [reward cutover](database.md#ordinary-reward-cutover).
For non-merged mining-only routes, keep both ends' pool settings off.

For merged LTC/DOGE, including SOLO/SOLO, keep the same enabled `mergedMining`
route on the LTC parent on every sender, recorder and payout owner, even if it
accepts no miners. Match `auxPoolId`, `routeRevision` and `requireAuxAddress`.
On a merged recorder that is not the payout owner, set root
`paymentProcessing.enabled: true` and `paymentProcessing.paused: true`.
Keep both pools enabled for accounting. Pooled recorders also need the
approved `persistence.postgres.mergedMiningLedger`.
The local pause prevents this recorder from running the payout processor.
Do not copy the sender's disabled root setting to a receiver or pause the
designated payout owner to isolate a recorder.
Merged senders need PostgreSQL. Follow [merged commissioning](merged-mining-litecoin-dogecoin.md#pooled-round-cutover).
Test isolated parent and auxiliary wins and verify the finder and both reward
stamps at the payout owner. Ordinary shares cannot prove route agreement.

Use bind mode and a distinct private CURVE secret per publisher. Enabled
BTC/BCH/LTC/DOGE pools require the same transport protection as PPS on **all**
endpoints, including mining-only pools, even with root payments disabled.
Never share an endpoint URL between different
publishers. A valid key proves publisher identity, not agreement on fees or terms.

### When a relay reward is held

The receiver does not credit a conflicting candidate as an ordinary share or a
payable block. Plain JSON, protobuf and accounting evidence goes into the
endpoint's private `<shareRecoveryFile>.relay-inbox-<endpoint-id>/reward-held.relay-<endpoint-id>`
with its terminal anchor. The endpoint ID is the lowercase SHA-256 of the UTF-8
configured URL. These files share the endpoint's `recoveryMaxOrigins` and
`recoveryMaxMiB` limits. Ledger-bound merged evidence retains its original
[separate recovery procedure](merged-mining-litecoin-dogecoin.md).

For an authenticated ordinary publisher the first disputed proof also creates
a nonpayable quarantined row per pool (`merged-conflict:relay-terms:`). This
blocks automatic allocation and new wallet batches even on another host.
Subsequent evidence stays in the inbox and changes the review revision.
These internal markers (including preview rows with no type) do not represent
discoveries or change public block counts, history or effort. Genuine quarantined
blocks remain visible. Ordinary statistics can still arrive.
If the database hold cannot be recorded, or the inbox is full or cannot be
flushed, the recorder requests fail-stop. **Pause remote writers immediately**:
a local journal or process stop cannot fence a disconnected database.

For a decoded batch containing ordinary reward disputes, the receiver first
flushes a private `<shareRecoveryFile>.relay-pending` file with the entire
batch (at most 16 frames). Independent database holds run alongside endpoint
inbox writes. Lock waits are limited to 3 seconds, statements to 5 seconds
and each transaction has a 10-second cancellation deadline independent of
graceful shutdown. The receiver removes the file only after both operations
succeed. Notifications follow persistence; a failed alert is not a failed write. A pool
logged as **remote payout protection unconfirmed** may have no database marker.
Inspect the fatal incident as well as every endpoint, including paused and
disconnected senders. A missing marker is not evidence that a pool is safe.

An interrupted or failed batch leaves a restart fence. A pending file, even
an empty or partial one, blocks normal startup. Pause remote payments and
stop writers. Preserve the file and reconcile its contents against **all**
inboxes, senders, database markers and any fatal sidecars. Overlapping copies
are evidence, not additional awards. Never replay this file. After independent
reconciliation, archive it intact outside the active path with its digest and
review record; complete the separate fatal-state procedure if required.
Database deadlines do not guarantee disk availability or protect frames
lost before the initial durable write.

Stop the sender, preserve all inboxes, terminal state and backups, and compare
the proof, finder, chain outcome and original terms with both hosts. Check all
intervening rounds, credits, batches and wallet sends. Use the
[independent reconciliation procedure](database.md#historical-credit-reconciliation).
Never import a disputed inbox with `-rs`, edit the fingerprint, delete the hold
to restart, or resend a payout. Recommission with sends paused.

### Resolving a relay reward hold

This is a manual, independently reviewed operation on the original PostgreSQL
ledger, not a bulk import. The marker covers the **whole pool**, not just the
first proof shown. A successful command does not establish entitlement.
The [resolver](../scripts/ops/resolve-relay-reward-hold.sql) requires the
original `public.blocks` with the ordinary reward migration, payout ownership
and paused wallet control v2. Both merged columns are optional; if present
they must have their migrated types and contain no evidence on the marker
or linked candidate. Mining-only sites without wallet control, non-public
ledgers and shared-round repairs require historical reconciliation. Do not
install dummy control tables or enable payouts just to clear a marker.

1. Pause the shared wallet control, finish or reconcile open batches, then
   stop **all** producers, recorders, importers and payment writers. Preserve a
   restorable snapshot. Rehearse on an isolated copy with its own approvals.
   Verify the original server, ledger and table identities independently;
   physical copies can share identifiers. Use a trusted database administrator
   and a private working directory. Do not grant the service or relay login
   administrative rights.
2. Inventory every endpoint for this pool, including retired ones, all fatal
   sidecars and partial writes. Verify terminal anchors and journal continuity
   against backups. Archive the files read-only. Create a private case manifest
   listing their hashes, every receipt, original sender and receiver terms,
   finder, receipt time, chain and coinbase verification, intervening rounds,
   ledger entries, payment batches, wallet evidence and a disposition per proof.
   Stop if any evidence is missing, any entitlement is uncertain, more than one
   winner needs restoration or a shared round could change. Use historical
   reconciliation instead; never infer terms from the current configuration.
3. Correct the sender. Independently confirm the authorized original terms
   against commissioning records. With writers still stopped, export the one
   open marker in UTC (supply `pool_id` as a psql variable):

```sql
SET TIME ZONE 'UTC';
SET DateStyle = 'ISO, YMD';
SET extra_float_digits = 3;
SELECT jsonb_build_object(
  'database', current_database(), 'system', (SELECT system_identifier::text FROM pg_control_system()),
  'database_oid', (SELECT oid::text FROM pg_database WHERE datname=current_database()),
  'blocks_oid', 'public.blocks'::regclass::oid::text, 'original', to_jsonb(b),
  'prior_resolutions', COALESCE((
    SELECT jsonb_object_agg(a.id::text,
      substr(a.transactionconfirmationdata, length('relay-resolved:')+1)::jsonb->>'approved_sha256')
    FROM public.blocks a WHERE a.poolid=b.poolid AND a.status='orphaned'
      AND a.type='relay-reward-hold' AND starts_with(a.transactionconfirmationdata,'relay-resolved:')
      AND (a.blockheight=b.blockheight OR lower(a.hash)=lower(b.hash))), '{}'::jsonb))
FROM public.blocks b
WHERE poolid=:'pool_id' AND status='quarantined'
  AND starts_with(transactionconfirmationdata,'merged-conflict:relay-terms:');
```

4. Check every `prior_resolutions` entry (audit row ID to original approval
   digest) against independently archived approvals, not just the database
   export. Keep the export's numeric precision; do not round-trip the JSON
   through a spreadsheet or editor that rounds numbers. The resolver repeats
   the export settings, rehashes the original UTF-8 documents, and checks
   their parsed reviews, ledger and marker identities and prior decisions.
   Missing documents (including older preview records), changed evidence
   or a broken chain require historical reconciliation. Do not generate a
   replacement document or recompute an approval to bypass a mismatch.
   A repeat no-entitlement decision
   must agree with the prior decision for that proof and finder. For a prior
   restore or duplicate, only a duplicate linking the same surviving candidate
   on the same terms is permitted. A restored winner may have progressed
   from pending to confirmed, but must retain its approved receipt time
   (including microseconds) and exact network difficulty. A pending candidate
   can still await maturity. Every confirmed candidate must have a finite,
   positive reward and exactly 100% confirmation progress. If either check
   fails, keep payouts paused and reconcile the original classification,
   balances and payments. Do not edit the values just to clear the hold.
   Preserve the chain. Changed conclusions,
   missing candidates, other observations (even genuine orphans) or conflicting
   holds require historical reconciliation. Never clear a prior audit row.

   Keep that JSON object intact and add only the fields for this decision.
   Use nonblank JSON strings except for the positive integer `candidate_id`.
   No duplicate keys, arrays or extra fields. Supply `approved_by`
   (independent reviewer), `reason` (case reference and justification),
   `evidence_sha256` (lowercase SHA-256 of the completed manifest), `inventory`
   (exactly `all endpoints reconciled`) and **one** `decision`:

   - `duplicate`: supply the existing `candidate_id`, independently verified
     `policy` (full ordinary-v2 SOLO fingerprint) and `coinbase_txid`. No new
     candidate is created. Check any previous payment separately.
   - `restore-solo`: only for a proven, absent ordinary custodial SOLO winner
     matching the marker, with no prior allocation. Supply the verified
     `policy`, `coinbase_txid` and original `received_utc` (UTC only, for example
     `2026-01-02T10:00:00Z` or `2026-01-02T10:00:00.123456Z`, 1–6 fractional
     digits when present). Relative dates and offsets are not accepted.
     This inserts **one pending block**, not shares, balances or payments.
     Do not use for PPS, direct, merged or pooled rewards, or to turn a
     mining-only stamp into proof of entitlement.
   - `no-entitlement`: only when **every** disputed receipt has independently
     been established not to represent an award and there is no corresponding
     block. A missing reply or a fee mismatch alone is insufficient.

5. Keep the final approval as one UTF-8 line without a trailing newline in
   `review.json`. Have the independent reviewer authorize its exact SHA-256
   separately. The digest checks integrity, not the reviewer's identity.
   Keep both approvals and the original evidence outside the application.
   Run from the repository or release root with the approved connection
   selected, using a secure administrator session (not a shared shell):

```bash
psql -X -1 -v ON_ERROR_STOP=1 -v approved_sha256="${APPROVED_SHA256:?}" \
  -c '\set review `cat review.json`' -f scripts/ops/resolve-relay-reward-hold.sql
```

6. On error or uncertain acknowledgement inspect the database before acting.
   Do not retry a send. Verify that the exact original ID is now an internal
   orphaned marker with `relay-resolved:` audit data, operator, exact document, approval digest
   and candidate reference. Recheck all unrelated holds. Preserve the inbox and
   anchors unchanged. Resolve any fatal incident separately before restart.
   Start with sends paused, verify policy and ledger checks, then under supervised
   resumption verify one classification, one finder allocation if confirmed,
   the commissioned fees and matching wallet receipts. Any discrepancy requires
   another freeze and review, not a second import.

## Durability boundary

The ordinary-share relay is ZeroMQ PUB/SUB, not an acknowledged durable queue:

- for statistical, non-PPS shares, a positive Stratum response proves admission to the local in-memory relay queue;
- it does not prove that the receiver or PostgreSQL stored the share;
- shares published while the receiver or route is unavailable are not replayed; and
- sender restart or sudden host loss can discard queued ordinary shares.

The receiver's PostgreSQL queue and recovery journal protect shares only after the receiver has
received them. Monitor the complete route and accept this statistical-share loss boundary before using relays. Merged
block candidates use separate synchronous PostgreSQL/recovery-journal persistence and are not
delegated to ordinary PUB/SUB delivery.

At the receiver, an accounting envelope commits atomically: transport loss can discard the
whole envelope, but cannot commit one chain without the other. Upgrade and migrate receivers before
senders, then stop old senders before enabling PPS or pooled merged mining. New senders use a new
protobuf wire discriminator; old receivers reject it, and new receivers reject accounting fields in
legacy frames. This is deliberately fail-closed rather than silently downgrading financial data.
The receiver validates paired projections against every configured pool, not only pools whose daemon
startup has completed, so a slow auxiliary daemon cannot make a valid envelope disappear during
receiver startup. The topic pool must still be online for normal telemetry attribution. Monitor
`miningcore_share_relay_unsupported_wire_format_total`; any increase means a sender/receiver version
mismatch is rejecting frames and requires immediate rollout correction.

All hosts participating in accounting must use synchronized UTC clocks. Evidence more than five
minutes in the future is rejected, and the recorder re-evaluates the replay horizon immediately
before its database transaction. Keep
`paymentProcessing.shareAccountingRetentionDays` identical on senders, receivers, recorders and the
payout owner; mismatched values can cause one host to reject evidence another still considers live.
Every PPS sender also requires PostgreSQL, local share partitions and both candidate/accounting
migrations. Before acknowledging a PPS share, its local recorder must commit the share receipt,
liability and balance atomically, or force-flush the authenticated recovery journal and terminal
anchor. This applies while local payouts are paused and to either PPS projection in a paired
envelope. Failed database and journal durability closes admission, suppresses positive responses
and retains a startup-blocking incident; database recovery alone cannot clear it. A lost commit
response remains uncertain and requires reconciliation.

PPS envelopes still travel through the relay. Senders and receivers must use the **same accounting
database**: immutable receipt identities deduplicate those writes. Separate databases sharing a
wallet are not one accounting or emergency-stop domain. Do not deploy a PPS relay sender without
its local recorder or rely on PUB/SUB delivery as proof of a liability. An accepted direct block
also retains its separate synchronous candidate-persistence boundary and protected journal fallback.

## Required PPS transport protection and upgrade

An enabled pool configured with the PPS scheme requires a bind-mode publisher and a
`sharedEncryptionKey` of at least **32 characters after trimming whitespace** on the sender
and every receiver endpoint. This check also applies when that pool's payment processing
is disabled. Generate at least 32 random bytes, as below; length alone is not entropy.
PPS connect-mode senders are rejected even if an external VPN or broker protects the link.

Before upgrading an existing PPS or custodial relay, inventory all participating versions and keys,
stop admission, and rotate `sharedEncryptionKey` on the publisher and its receivers if
older logs containing the CURVE public key exist. Earlier versions logged that public
key; anyone with it and network access could subscribe and read addresses, workers and IPs
without knowing the secret. The public key does not permit publisher impersonation, but
removing old log lines does not revoke a copy. Rotate the secret to change the publisher
identity, protect retained logs, restrict listener access and verify the new route before
resuming admission. Do not reprint either key in incident records.

Set the originating `clusterName` before admitting work. Source identity is part of the
accounting receipt. Pearl records it before its first durable commit; relay serialization
uses a separate copy and preserves identified financial envelopes, including historical
receipts whose source is null. Republishing from another cluster must not rewrite them.

## Recommended bind mode

In the usual topology, each sender binds one protected relay endpoint and the central recorder
connects to it. Generate a different long random secret for each sender/receiver relationship and
keep the port private to the participating hosts.

For example, generate a secret and copy the complete single-line output into both configurations:

```console
openssl rand -base64 32
```

Sender:

```json
"shareRelay": {
  "publishUrl": "tcp://192.0.2.20:5555",
  "connect": false,
  "sharedEncryptionKey": "CHANGE_ME_RELAY_SHARED_SECRET"
}
```

Receiver/recorder:

```json
"shareRelays": [
  {
    "url": "tcp://192.0.2.20:5555",
    "sharedEncryptionKey": "CHANGE_ME_RELAY_SHARED_SECRET"
  }
]
```

`192.0.2.20` is a documentation-only address; replace it with the sender's private address or DNS
name. The endpoint must be reachable from the receiver. Bind to an interface appropriate for the
host and restrict the port with host and network firewalls. Never commit the shared secret or place a
real secret in an issue, log excerpt or example configuration.

The built-in CURVE configuration encrypts relay traffic and allows the receiver to authenticate the
sender. It does not authenticate or authorise receiver clients on the sender because Miningcore does
not configure a ZeroMQ Authentication Protocol (ZAP) handler or client-key allowlist. Any client that
knows the sender's CURVE public key and can reach the endpoint may subscribe without the original
`sharedEncryptionKey`. Restrict the relay port to the intended receiver hosts with host and network
firewalls or a private VPN. Use an operator-managed ZeroMQ proxy with client authentication when the
sender must also verify receiver identity.

The first publisher/subscriber connection has the normal ZeroMQ slow-joiner window. Start the
receiver before admitting miners to a new sender and confirm receiver logs and PostgreSQL inserts
before moving traffic.

## Connect mode

`"connect": true` makes the sender connect instead of bind. Use it only with an operator-managed
ZeroMQ proxy/broker that binds the matching endpoint. Miningcore receivers also connect, so simply
setting connect mode on a sender without a broker leaves no side listening.

Miningcore intentionally rejects `sharedEncryptionKey` on a connect-mode sender because its built-in
Curve setup assumes that the sender is the Curve server. If a broker topology is required, protect
and authenticate that transport outside this built-in bind-mode arrangement and validate it in the
actual deployment lab.

This connect-mode option is unavailable for PPS and all BTC/BCH/LTC/DOGE
routes, including mining-only. Use the protected bind-mode arrangement above.

## Bounded transport, fail-stop and monitoring

**All relay senders, including PPLNS/PROP, stop mining admission** on an oversized frame,
serialization failure, local queue saturation or publisher exception. The rejected share
cannot receive a positive response. This intentionally avoids continued admission through
a known broken route: missing ordinary PPLNS/PROP shares can affect payout weighting.
Preserve recovery evidence and restore the route before restarting; ordinary network copies
lost before failure are not automatically replayed.

The local publisher queue holds at most **4,096 messages / 16 MiB of serialized payload**,
with a **1 MiB per-frame limit**. PUB and SUB native high-water marks are **128**, and the
receiver's managed native-message queue is **128**. Compared with ZeroMQ's usual 1,000-message
native default, these bounds reduce memory exposure but can increase silent loss during
ordinary-share bursts. They are queue bounds, not a total-process-memory guarantee.

Monitor these publisher series separately from receiver health:

- `miningcore_share_relay_queue_depth` and `miningcore_share_relay_queue_capacity`;
- `miningcore_share_relay_queue_high_watermark`;
- `miningcore_share_relay_queue_bytes` and `miningcore_share_relay_queue_byte_capacity`;
- `miningcore_share_relay_queue_rejected_total`.
- `miningcore_share_relay_accepted_total` and `miningcore_share_relay_native_send_total`.

The two totals count successful local enqueue and native PUB send, respectively. Neither
is a receiver acknowledgement. Native congestion or a missing subscriber can discard shares
while both totals agree and the rejection counter remains zero. The native-loss integration
test compares these boundaries with real recorder rows in PostgreSQL after a FIFO tail marker
has persisted; it covers PPLNS and PROP with a stalled receiver and no receiver at all.

For a dedicated ordinary-share route, assign the same `relay_group` scrape label to its senders
and its **one designated** receiver, and separate them with `role=relay_sender/relay_receiver`.
An example discrepancy alert is:

```yaml
- alert: OrdinaryRelayDeliveryDiscrepancy
  expr: >-
    sum by (relay_group) (increase(miningcore_share_relay_accepted_total{role="relay_sender"}[10m]))
    - sum by (relay_group) (increase(miningcore_valid_shares_total{role="relay_receiver"}[10m])) > 10
  for: 5m
  labels:
    severity: critical
  annotations:
    summary: "Accepted relay shares exceed receiver observations; inspect durable accounting"
- alert: OrdinaryRelayReceiverMetricsMissing
  expr: >-
    count by (relay_group) (miningcore_share_relay_accepted_total{role="relay_sender"})
    unless on (relay_group)
    count by (relay_group) (miningcore_valid_shares_total{role="relay_receiver"})
  for: 1m
  labels:
    severity: critical
```

Choose the count/window from the pool's financial loss budget and observed scrape/processing
delay; 10 shares is only an example. Also alert on failed scrapes (`up == 0`), recorder recovery
or fail-stop, and queue pressure. Receiver telemetry precedes persistence and must not be
treated as durable evidence. During an alert, stop the affected ingress, drain healthy queues,
and compare the sender totals for the incident interval against PostgreSQL shares grouped by
pool/source, preserving timestamps and the counter-reset history. Account for block-only and
merged-mining envelopes separately; the example is not valid for mixed routes or broadcast
receivers without adapting the expected multiplicity. Do not automatically repay, synthesize
missing shares, or clear an incident because telemetry alone matches.

Operating PPLNS/PROP through PUB/SUB requires explicit operational acceptance of this lossy
boundary in the deployment record. If missing weight-bearing shares is unacceptable, keep
their recorder local to the ingress and do not deploy this remote-recording topology. Durable
receiver acknowledgement/replay is not supplied by the emergency wallet-stop feature.

Alert on rising occupancy and any rejection. Also compare sender accepted-share rates with
receiver `miningcore_valid_shares_total` rates per pool, inspect recorder queue/recovery
state, and reconcile accounting receipts/credits in the shared database. An empty publisher
queue proves neither network delivery nor receiver processing. PPS local receipts protect
liabilities; they do not make receiver-side telemetry complete. PPLNS/PROP weighting retains
the documented ordinary-share loss boundary.

Relay serialization is serialized before allocating its snapshot and payload buffers. Concurrent
producers therefore cannot each allocate a maximum-size intermediate payload while waiting for
the queue lock. The 16 MiB limit still covers only queued payload bytes: one active serializer,
one native send, native socket queues, caller-owned shares and the rest of Miningcore consume
additional memory. The concurrent near-limit regression reports process peak resident memory,
allocated managed bytes and GC collection deltas; these are observations, not a memory SLA.
Monitor process/container resident memory separately from queue occupancy and alert at 80% of
the memory budget established in staging, with a critical alert before the container/host OOM
limit. Include sustained GC pressure and increasing submission latency in that alert policy.
Do not use the 16 MiB queue limit as the container memory limit.

For PPS pools, alert on submission latency as well as queue pressure. The existing
`miningcore_stratum_request_execution_time` summary measures complete request duration in
milliseconds, including validation and the acknowledgement durability wait. For example,
adapt this five-minute **mean** latency alert to your pool IDs and workload:

```yaml
- alert: PpsSubmitLatency
  expr: >-
    rate(miningcore_stratum_request_execution_time_sum{pool=~"pps-pool-a|pps-pool-b",method="mining.submit"}[5m])
    / rate(miningcore_stratum_request_execution_time_count{pool=~"pps-pool-a|pps-pool-b",method="mining.submit"}[5m]) > 250
  for: 5m
  labels:
    severity: warning
  annotations:
    summary: "PPS submit latency exceeds the configured operating threshold"
```

Use the protocol's actual submit method label for other coin families. This is not a p99
or pure database-latency measurement; native proof verification can dominate Pearl requests.
The measured capacity p95/p99 values and hardware limitations are in the
[wallet-stop evidence](emergency-wallet-stop.md#measured-pps-capacity). Validate thresholds
on the deployment hardware rather than treating the example as a universal SLA.

## Receiver and database configuration

The receiver requires PostgreSQL and the same enabled pool IDs and coin definitions needed to
interpret incoming shares. Enable cluster payment processing only on the intended
payout owner. Match pool reward terms across hosts. Use an absolute `shareRecoveryFile` path on separately monitored or reserved storage
where possible.

With a partitioned `shares` table, create an exact partition for every enabled receiver pool before
startup. Database setup, migrations and recovery are covered by the [database guide](database.md).

## Validation checklist

1. Start PostgreSQL, the receiver, and then each sender.
2. Confirm the sender reports its bound/connected endpoint and the receiver reports each monitored
   source without exposing shared secrets.
3. Submit a low-risk test share through every sender and verify it appears once in PostgreSQL with
   the expected pool, miner, worker and source timestamp.
4. Confirm the central receiver is the only payout owner. On an isolated regtest,
   verify one accepted candidate appears exactly once with the correct finder
   and reward terms. Statistics alone do not prove this. Exercise a mismatched
   fee and verify retention, no credit, and a wallet hold across restart.
5. Interrupt the relay port, verify monitoring detects the outage, restore it and confirm new shares
   resume without duplicates.
6. Record explicitly that ordinary shares sent during the interruption were not replayed.
7. If merged mining is enabled, verify synchronous parent/auxiliary block persistence, one paired
   ordinary envelope, the required migrations, and replay suppression at the receiver.

The repository includes `scripts/regtest/validate-physical-relay.sh` for a final physical-path check.
Its arguments and PostgreSQL environment variables are described in the
[merged-mining validation plan](merged-mining-litecoin-dogecoin.md#pre-production-validation).
