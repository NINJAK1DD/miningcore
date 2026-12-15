# Zano: temporary SOLO-only operation

Until [#334](https://github.com/NINJAK1DD/miningcore/issues/334) is qualified,
an enabled Zano pool must explicitly select **SOLO**. This is a financial
integrity safeguard, not removal of pooled mining from the roadmap. The same
proof must not earn pooled credit more than once. We have not established
production loss or qualified distributed proof ownership. Do not start
mainnet mining until the current fork and wallet have passed live
qualification. Use a separate cluster, database, wallet and recovery
directory for Zano. Payout ownership is cluster-wide: one unresolved
Zano transfer can stop BTC or merged LTC/DOGE payouts in the same cluster.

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

## Network and wallet terms

Set pool-level `zanoNetwork` to `mainnet` (the default) or `testnet`.
The prefixes are identical; an address or missing `getinfo` fields cannot
identify a chain. Miningcore checks `getblockheaderbyheight` at height zero
against the pinned genesis for the selected network. Compare the full
`block_header.hash` with `MainGenesis` or `TestGenesis` in the
[Zano network policy](https://github.com/NINJAK1DD/miningcore/blob/00c914f199d8e44170d5ae77badab3dc051878f1/src/Miningcore/Blockchain/Zano/ZanoDeployment.cs#L20-L21).

Checks run at startup, on template reads, during classification and before
wallet admission. The template and genesis RPCs share a five-second refresh
budget. A changed height, parent or difficulty withdraws old work immediately;
replacement work waits for verification. After a validated find is durably
reserved, the pool attempts `submitblock` once without another genesis RPC.
The submission response never authorizes settlement. If identity cannot be
verified, check the selected network, daemon endpoint, wallet connection and
genesis before resuming. Use a single trusted direct endpoint; separate
RPC calls cannot authenticate an untrusted proxy or prevent routing changes
between calls. Do not switch networks to get past a hold. The v3 Zano
fingerprint binds genesis. Prior preview fingerprints cannot establish the
network: preserve the old ledger, reconcile and use a fresh ID.

Reward terms are fixed **for the life of a pool ID**, even after every block
is confirmed or orphaned. A settled block can still back unpaid balances.
The fingerprint covers the pool address, Zano subfamily, all standard,
integrated and auditable prefixes on both networks (including reserved
formats), SOLO scheme, recipients (including zero-percent entries),
`smallestUnit` (exactly **1000000000000**), `blockrewardMultiplier` (greater
than zero and at most one, with at most 12 significant fractional digits), and these effective payment settings:

- `keepTransactionFees`: the starter explicitly selects **true** (miner
  pays). If omitted the unchanged default is false (pool pays). When true the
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

With a 1 ZANO finder liability, 1 ZANO unlocked and a 0.01 fee, the
starter pays 0.99 and debits 1 including the fee. Pool-funded mode requires
1.01 unlocked and pays the full 1. Without that reserve the liability stays
on the ledger. Monitor unlocked funds **after subtracting all outstanding
liabilities** against planned fees (one per page or integrated payment).
Fund a separate reserve, never another miner's balance. Investigate
`Payment deferred` warnings and check sync, maturity and pending batches.
Do not change fee responsibility on an existing ID.

Before each pool-funded transfer, unlocked funds must cover **all positive
balances for this pool ID + pending awards + the requested fee**. The ledger
snapshot includes miners below threshold and never offsets their balances
against debts. The wallet can unlock a coinbase before Miningcore's 60-block
confirmation threshold. That reward is not fee capital. For example, with
1 ZANO credited and 1 ZANO awaiting credit, 2 unlocked is insufficient:
the pool needs 2.01 for a 0.01 fee.

This deliberately requires more liquidity than the current transfer alone.
The [pinned wallet's total](https://github.com/hyle-team/zano/blob/09c052615e8327aca7d8c849f80d97f3342cc3d4/src/wallet/wallet2.cpp#L3772)
can include unconfirmed incoming funds. Do not treat it as proven backing.
For pool-funded fees, budget extra **unlocked** funds equal to the awards
still inside the roughly 10-block coinbase unlock window, plus headroom for
locked change. For example, 10 ZANO credited, 5 pending and a 0.01 fee
require 15.01 unlocked. With 10.01 unlocked and 5 locked, the page waits
even if the wallet reports 15.01 total. Frequent wins can prolong this
delay. Keep the starter's miner-funded fees for initial qualification;
never change existing fee terms to bypass a deferral.

The handler checks each pending proof against the canonical header and
bound reward terms, including immature rewards. Confirmation replaces the
provisional award with ledger balances in one transaction. Final orphaning
releases it. Incomplete evidence, a competing tip or a quarantined candidate
defers pool-funded payment until classification or reconciliation resolves
it. Never change block status manually to release funds.

Monitor `miningcore_zano_fee_reserve_deferrals_total` by pool and read the
corresponding warning. Check daemon and wallet sync first. An earlier page
can temporarily lock change: if total funds suffice, wait for the outputs
to unlock and let a later cycle retry the unpaid page. Allow headroom for
change and one fee per transfer. A deferral is not proof of insolvency.
This is a snapshot, not a reservation of funds: dedicate one wallet to one
pool ID and one payout writer. External obligations and concurrent external
spends are outside this check.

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

The manager and payout handler check the loaded wallet's `getaddress` at
startup and payout configuration. The handler checks again immediately
before each transfer. On **Zano wallet identity check failed**, the affected
transfer was withheld. Verify the service, network and wallet file, restore
the original wallet and recheck existing payments before resuming. Never
rotate addresses to clear a mismatch. Identity and transfer are separate
RPCs: do not load-balance wallets or switch files behind a running endpoint.

Only a signed transfer response with a valid transaction hash is recorded
as paid. The pinned wallet's address, payment-ID and argument validation
errors (`-2`, `-5`, `-6`) are pre-submission refusals. Error `-4` is a
**generic transfer failure**, not a size limit. There is no automatic
split transfer or retry. A missing or malformed transaction identity,
interrupted response or unclassified error leaves ownership unresolved.
Pause payouts, preserve the batch and wallet history, and follow the
[reconciliation procedure](emergency-wallet-stop.md#read-only-reconciliation-evidence-report).
Do not replay a send or release ownership on the basis of an RPC error.

Standard recipients are paid in separate pages. Success alerts show the
submitted destination total, gross ledger debit, requested fee and who
funded it. A conflicting or malformed returned `tx_details.fee` requires
reconciliation; a missing fee is not independent confirmation. A
**Payout Processing Interrupted** notice reports conclusive results by
category, in gross ledger units. For example, if genesis verification fails
before the second page of 63 recipients, 31 may already have been paid and
32 not attempted. Verify the daemon and the payment records before resuming.
Do not resend the first page. A pre-send check alone does not leave wallet
ownership on hold.

**Zano wallet save unconfirmed** means `store` did not confirm a positive
wallet file size, wallet identity could not be verified for the save, or
a later interruption prevented the save after an earlier page committed.
In the last case the handler issues a warning without another wallet RPC.
Follow the original payment outcome, including any reconciliation hold.
Check storage, permissions, the active file and transaction history before
restarting. This alert does not undo a committed debit. Do not resend a
payment because of a save warning.

If a later reply is lost,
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
an invalid-share strike. The last eight distinct evicted header IDs per
connection are retained for stale classification only, not for credit.
Repeated polls of one replacement header cannot displace that history.
Unknown or older IDs still count as invalid; current duplicates remain
duplicates. Even brief daemon failures can interrupt work:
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
Measure template and genesis RPC latency and compare refresh triggers with
completed refreshes under load. At 250 ms, polling alone can generate four
template and four genesis requests per second. Slow refreshes coalesce;
repeated timeouts warrant checking daemon capacity, not bypassing verification.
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
Before each future hard fork, update and verify `libzanonote` against
the new daemon before activation. Unknown fork IDs (including 8) fail
closed: work is withdrawn until a compatible library is installed.
Rehearse [the activation and wallet checks](../scripts/test-lab/README.md#zano-fork-rehearsal).
Use the [NVIDIA GPU rehearsal](../scripts/test-lab/README.md#zano-nvidia-gpu-rehearsal)
for real V1 proofs, target checks on every push and poll, and per-height
PostgreSQL checks on the private HF6 chain. Duplicate and stale counts cover
submissions processed during active collection only, not wire arrival order
or frames drained at shutdown.
Every valid hash is a candidate at network difficulty one, so credit is
capped at one. This does not test the pool's non-candidate difficulty
enforcement, receipt-time credit or miner adoption of the raised target.
Neither that sample nor the CPU submissions qualify other miner versions, live HF7, production
difficulty, long-running memory use or wallet restart/reconciliation.
Use the [extended private TESTNET run](../scripts/test-lab/README.md#extended-zano-hf7-qualification)
for actual fork activation, competing-block classification and ambiguous-send
checks. The miner and wallet tests have separate ledgers: they are not a
proof-to-payment trace or approval to operate on mainnet.
Keep those gates open and pooled operation disabled until #334
has independent review and complete production evidence.
