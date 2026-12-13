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
The fingerprint covers the pool address, Zano subfamily and address prefixes,
SOLO scheme, recipients (including zero-percent entries), `smallestUnit`
(positive integral atomic units per coin) and `blockrewardMultiplier` (greater
than zero and at most one). Finalise these before mining. They are checked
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

## Work withdrawal and candidate reconciliation

A different parent at the same height, a rollback, or an advance invalidates
old work. If the replacement fails verification, the pool withdraws work and
alerts once per outage. Polls return `work temporarily unavailable`. Check
daemon synchronisation, the parent and support for committed `extra_text`.
Publishing resumes on a verified template. Do not disable the commitment check.

The pool commits a pending block with the finder, height, block hash, mining
header, nonce and original terms **before** calling `submitblock`. A reservation
failure prevents submission. A pending row alone does not prove a send or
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
At 100 accepted shares/second allow for 8.64 million rows per day. Stop intake
before exhausting disk. Do not expire nonce entries or delete historical
shares by date: the first stamped block cannot prove which earlier or later
rows belong to a reconciled ledger, especially after journal recovery.
Testnet CPU submissions
do not certify third-party miners, production difficulty, long-running memory
use or live financial settlement. Keep pooled operation disabled until #334
has independent review and complete production evidence.
