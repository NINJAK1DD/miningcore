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
   payments paused, check the selected network and wallet, confirm miner
   identity and verify that the expected finder is credited only once in
   an isolated rehearsal before enabling real transfers. Monitor disk usage:
   SOLO wins do not prune Zano share history during this restriction.

New candidates carry the original SOLO terms even when payment processing
is off. Startup refuses conflicting or unstamped blocks and financial history
without confirmed reward evidence. A hold is not a repair. An empty check is
not proof that an ID is unused: offline journals, other databases and old
writers are outside its view. Do not mix versions. For rollback, stop new
writers and reconcile post-cutover work before restoring the matching software
and ledger together. Never run old writers on new liabilities.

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
distributed or durable nonce database. A crash between daemon acceptance
and recording still requires operator reconciliation. Testnet CPU submissions
do not certify third-party miners, production difficulty, long-running memory
use or live financial settlement. Keep pooled operation disabled until #334
has independent review and complete production evidence.
