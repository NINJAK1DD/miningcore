# Zano: temporary SOLO-only operation

Until [#334](https://github.com/NINJAK1DD/miningcore/issues/334) is qualified,
an enabled Zano pool must explicitly select **SOLO**. This is a financial
integrity safeguard, not removal of pooled mining from the roadmap. The same
proof must not earn pooled credit more than once. We have not established
production loss or qualified distributed proof ownership.

The check uses the resolved template, including custom coin aliases. It stops
the whole live startup before hosted services start. PPLNS, PPLNSBF, PROP,
PPS, PPBS and missing or unknown schemes are not allowed. Disabling either
payment switch or pausing the wallet does not isolate recorded work from
later settlement. There is no override.

## Upgrading an existing installation

1. Stop all Zano submitters, relay processes and payout writers. Preserve
   the original binaries, configuration, wallet records, PostgreSQL backup
   and unmodified recovery files. Verify a restore away from production.
2. To keep unrelated pools running, disable the Zano pool on every host
   (`enabled: false` on the pool, **not** on payment processing). Keep its
   historical ID reserved. Do not mount its journal on another writer.
3. Reconcile accepted shares and suspected duplicates, pending and disputed
   blocks, balances, fees, payments, open wallet batches and unimported
   receipts under their **original** terms. Neither height nor a current
   configuration proves historical ownership. Do not change a pooled ID to
   SOLO, mark awards paid, rewrite receipts or replay a wallet send to
   clear a hold. Keep uncertain liabilities paused for explicit review.
4. For new SOLO work, use a fresh, unique pool ID, dedicated wallet,
   separate recovery path and a reconciled database. Do not copy financial
   rows to the new ID. Even an older SOLO ledger without recorded terms
   may need to stay offline. See [the starter example](../examples/zano_pool.json).
   Replace all placeholders; the sample ID is not a migration instruction.
5. Apply the [database upgrade requirements](database.md) including
   `add_ordinary_reward_policy.sql` before starting. Start with cluster
   payments paused as in the example. This configuration pause suspends
   **both block reconciliation and wallet sends**. It is not a way to test
   settlement. Rehearse on an isolated network with a separate database
   and test wallet, unpause there, and verify one finder credit, one wallet
   debit and no repeat after restart before enabling production transfers.

Reward terms are fixed **for the life of a pool ID**, even after every block
is confirmed or orphaned. A settled block can still back unpaid balances.
The fingerprint covers the pool address, Zano subfamily, all standard,
integrated and auditable prefixes on both networks (including reserved
formats), SOLO scheme, recipients (including zero-percent entries),
`smallestUnit` (exactly **1000000000000**), `blockrewardMultiplier` (greater
than zero and at most one, with at most 12 significant fractional digits), and these effective payment settings:

- `keepTransactionFees`: false by default (pool pays). When true the
  transaction fee is deducted from the destinations in whole atoms. Spare
  atoms are charged first in descending balance order, breaking ties by
  ordinal address. The ledger debit includes the miner's fee.
- `maxFee`: default and floor 10000000000 atoms (0.01 ZANO). This is
  the exact fee per transfer, not permission to increase it automatically.
  Startup, classification and each transfer check the daemon's `minimum_fee`.
  Missing evidence or a higher minimum prevents mining startup, including
  on restart. Check the startup error even if the admin notification cannot
  be delivered. On a running pool it holds settlement; the payout manager
  alerts once per continuous fee outage per pool configuration. Verify
  the daemon. If the increase persists, reconcile the old ledger and use
  a fresh ID with suitable terms. Never raise the fee on the existing ID.
- `maximumDestinationPerTransfer`: **1–31**, default **31**. The pinned
  post-HF4 wallet permits 32 outputs including change and returns change
  in one output. One slot is always reserved for it. Do not deploy on
  pre-HF4 networks: they can split amounts and change into multiple outputs.
  An explicit 32 or 256 fails startup. Older previews that
  implicitly used 256 also have different recorded terms; do not lower
  the value and reuse the ID. Reconcile before cutting over.

An unrepresentable or zero award stays pending. A balance too small to
cover its fee is retained without debit. The remaining recipients share
the exact fee, recalculated until every payment is positive. Integrated
destinations are paid separately. Review both payment thresholds against
the full fee so even a single eligible miner can receive a payment. Finalise financial terms before mining. They are checked
even with payments disabled. Verify the daemon network separately: address
prefixes alone cannot distinguish every network. A different fingerprint,
including one from a prior preview build, requires restoring the original
terms or reconciling and cutting over to a fresh ID. Never edit stored hashes.

Startup refuses conflicting or unstamped blocks and financial history
without confirmed reward evidence. A hold is not a repair. An empty check is
not proof that an ID is unused: offline journals, other databases and old
writers are outside its view. Do not mix versions. For rollback, stop new
writers and reconcile post-cutover work before restoring the matching software
and ledger together. Never run old writers on new liabilities.

## Supported destinations

Use a classic standard address (64-byte key payload) for the pool wallet.
For miners and fee recipients, use a classic standard address or a classic
integrated address with an eight-byte payment ID that is not all zero.
An integrated destination must not resolve to the pool wallet's own
spend and view keys. This applies at login, to fee recipients and before
sending. Unsupported existing balances remain unpaid for reconciliation. Use
`address.worker` for a named worker. Separate IDs such as
`standard#64hexcharacters.worker` are refused on every login method, and
are not supported for reward recipients even when payments are paused.
The pinned wallet rejects transaction-wide `payment_id`. Historical
`standard.64hexcharacters` balances stay on the ledger. Do not strip,
rewrite or reassign a suffix: reconcile the intended recipient and any
prior wallet activity under the original terms.

Flagged/new-format addresses, auditable addresses, V2 integrated addresses
and other integrated ID sizes are **not qualified** under #334. Unsupported
destinations cannot log in or receive transfers. Reconcile historical
destinations under their original terms. A matching prefix alone is not
proof that a wallet supports the payload.

## Wallet outcome and reconciliation

Only a signed transfer response with a valid transaction hash is recorded
as paid. The pinned wallet's address, payment-ID and argument validation
errors (`-2`, `-5`, `-6`) are pre-submission refusals. Error `-4` is a
**generic transfer failure**, not a size limit. There is no automatic
split transfer or retry. A missing or malformed transaction identity,
interrupted response or unclassified error leaves ownership unresolved.
Pause payouts, preserve the batch and wallet history, and follow the
[reconciliation procedure](emergency-wallet-stop.md#read-only-reconciliation-evidence-report).
Do not replay a send or release ownership on the basis of an RPC error.

Standard recipients are paid in separate pages. If a later reply is lost,
earlier committed pages stay paid. Identify the uncertain page and verify
wallet history against individual payment rows and balances before recovery.
The destination limit does not bound the number of inputs or transaction
size. For recurring failures, check wallet fragmentation and size limits.
Only after reconciliation, consider wallet-supported consolidation under
separate change control, or a lower prospective payout threshold to avoid
accumulating large balances. A threshold change does not split existing
debt. Keep Zano on isolated payout infrastructure during qualification:
a single unresolved batch can hold ownership for other pools.

## Work withdrawal and candidate reconciliation

A different parent at the same height, a difficulty change, a rollback or
an advance invalidates old work. On an unavailable or inconsistent daemon
response, even at the same tip, the pool withdraws work and
alerts once per outage. Polls return `work temporarily unavailable`. Check
daemon synchronisation, successful status, hexadecimal blob, serialized
parent and generation height, ProgPoWZ epoch seed and committed `extra_text`.
Publishing resumes on a verified template. Do not disable the commitment check.
A slow refresh queues at most one further read. If `blockRefreshInterval`
is omitted, zero or negative, the manager polls every second even with active work.
A positive interval sets the polling period in milliseconds. Notifications
are hints, not a substitute for direct polling. A missing publisher or
repeated topic cannot suspend the timer.
Previously issued work withdrawn by the pool is stale (code 21), not
an invalid-share strike. Even brief daemon failures can interrupt work:
the manager does not assume the previous tip is still canonical.

The pool commits a pending block with the finder, height, block hash, mining
header, nonce and original terms **before** calling `submitblock`. A reservation
failure prevents submission. After validation, miner disconnects cannot
cancel the reservation. Reservation and submission each have a separate
10-second cancellation budget. Allow at least 25 seconds for Zano Stratum
drain on service stop. A **Zano candidate not submitted** alert means
PostgreSQL did not confirm the reservation; a valid find can be lost.
Check connectivity, locks and pending claims immediately. A local file
cannot prove ownership on the approved payout ledger. This is not a
direct-to-miner coinbase: do not send without confirmed finder evidence.
A pending row alone does not prove a send or
acceptance. A lost reply, explicit rejection or process exit cannot erase
that row. Never resubmit the proof or grant a manual reward from a log line.

To investigate, use a read-only database session:

```sql
SELECT poolid, blockheight, hash, status, created
FROM blocks WHERE poolid = 'zano-solo' AND status = 'pending'
ORDER BY blockheight, created;
```

Replace the example ID. Compare the hash with the trusted daemon's
`getblockheaderbyheight` for that height. With reconciliation running,
an immature header stays pending. Only a mature canonical match with
consistent proof and reward evidence can pay; a mature competing hash
orphans the pending claim. If evidence is unavailable or inconsistent,
preserve the database and daemon history and investigate before resuming.
Redact addresses and proof material in support requests.

## Supported boundary and qualification

Use one local Stratum manager per pool, a trusted directly connected daemon,
local accounting in PostgreSQL and a single payout writer. Use a separate
cluster for relay pools. Relay senders, receivers, disabled internal Stratum
and external block-template streams are refused for enabled Zano. The daemon
must commit the requested `extra_text` to the mining header. Each manager
starts with fresh random text, so a restart or sibling manager produces
different work. Do not clone or resume a running process image.

One template owns accepted nonces across workers, polls and retargets.
See [receipt-time credit](difficulty-assignment-grace.md). This is not a
distributed or durable nonce database. During qualification monitor template
age, nonce count, managed memory, GC pauses and PostgreSQL table/index growth.
Use the pool-labelled Prometheus series `miningcore_zano_template_issued_seconds`
(Unix time, zero when withdrawn), `miningcore_zano_template_nonces` (sampled
on successful template updates) and the counter
`miningcore_zano_candidate_reservation_failures_total`. Alert on any counter
increase and on a stalled or missing poll; a stale sample is not a memory
bound. During the #334 soak compare template RPC and native verification
duration against the refresh interval; record coalesced refresh pressure,
CPU, candidate reservation and submission latency, heap and GC alongside
`SELECT pg_total_relation_size('shares'), pg_database_size(current_database());`
(include individual partitions if applicable).
At 100 accepted shares/second allow for 8.64 million rows per day. Stop intake
before exhausting disk. Do not expire nonce entries or delete historical
shares by date: the first stamped block cannot prove which earlier or later
rows belong to a reconciled ledger, especially after journal recovery.
Testnet CPU submissions
do not certify third-party miners, production difficulty, long-running memory
use or live financial settlement. Keep pooled operation disabled until #334
has independent review and complete production evidence.
