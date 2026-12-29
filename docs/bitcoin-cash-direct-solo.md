# Bitcoin Cash direct-coinbase SOLO

This is an opt-in change for **new BCH work**, not a change to the default
custodial BCH pool. Do not enable production hashing until the independent
financial and consensus review, hardware exercise and release checks in
[issue #343](https://github.com/NINJAK1DD/miningcore/issues/343) are complete.
A miner still trusts the operator to build honest jobs and submit a solution
promptly. Direct distribution removes custody of the finder reward, not that trust.

## Contract

Copy the [direct example](../examples/bitcoin_cash_direct_solo_pool.json)
outside the checkout. Replace every placeholder, restrict listener access and
keep the daemon, database, admin and recovery files private. Use:

- Bundled `bitcoin-cash`, `addressType: "BCash"`, internal SHA-256d Stratum V1,
  PostgreSQL and both levels of payment processing enabled. Require SOLO and
  the literal JSON Boolean `soloCoinbasePayout: true`. False or absent means
  custodial BCH. Do not duplicate or alias the flag. No merged mining, relay,
  remote recorder, custom template stream or BTC BIP54 option.
- One trusted, synchronized **Bitcoin Cash Node 29.2.0** endpoint on mainnet
  or isolated regtest. Use the original wallet endpoint for old liabilities.
  Verification includes the daemon subversion, chain, mainnet fork block 478559
  (regtest uses its genesis), and local versus RPC CashAddr script. Genesis
  alone does not distinguish BTC. Never load-balance different nodes behind
  this endpoint. RPC checks cannot authenticate a malicious node.
  The mining version is deliberately pinned to the release qualified by this
  procedure; a newer BCHN version needs its own consensus and regtest review
  before adding it to the accepted list. BCHN 29.x is scheduled to disable
  RPC at 12:00 UTC on 15 May 2027. Qualify and deploy its successor well before
  that deadline; do not rely on disabling BCHN's expiry as a production plan.
  Existing direct rows can still be reconciled on the same verified chain
  when the mining version changes, but new work remains paused until it is
  qualified. During operation, RPC disabled/expired (`-100`) pauses BCH work
  and reconciliation, not other pools. The first disabled-RPC response during
  node verification logs an error and attempts one financial/security admin
  alert. If disabled replies continue, the first such reply at least an hour
  after the last log emits a warning (`BCHN RPC still disabled (-100)`), even
  without admin notifications configured. It does not resend the alert.
  Mining and settlement share this interval per pool in each process. A successful
  node verification re-arms it; warm-up and transport failures do not.
  Check daemon expiry, restore a qualified endpoint on the original chain and
  confirm fresh work and reconciliation. Starting without verified RPC still
  fails startup. A contradictory identity can stop the entire process;
  isolate pools that must remain available independently.
- Use the full lowercase `bitcoincash:q…` P2PKH CashAddr for each mainnet
  destination (`bchreg:q…` on regtest). Log in as the address, optionally
  followed by a single dot and a nonempty worker name. No spaces, legacy
  Base58, BTC, testnet, token-aware, P2SH or prefixless addresses. Use wallets
  that support receiving and spending mined outputs; do not assume exchange
  deposit addresses do. Confirm control and backup of each destination.

CashAddr permits omitting the network prefix for display. Existing custodial
logins are unchanged. Before opting in, configure each miner with the full
prefixed address and check that its firmware preserves the colon and prefix.
A prefixless direct login is refused; Miningcore does not guess the network
or substitute another script.

Remove the example 2% recipient for a fee-free pool. Up to 64 positive fee or
donation entries are sorted by script hex after the finder. Each gets
`floor(coinbasevalue × percentage / 100)` satoshis; the finder gets the
entire remainder, including rounding dust. Percentages must be nonnegative
with at most eight decimal places and total less than 100. Zero entries are
ignored. Active scripts must be
distinct, including the finder; each output must be at least one satoshi.
A fee equal to the miner's script is a login error, not a redirect.

BCHN supplies the transaction order, height and reward (subsidy plus fees).
The durable outbox limits the **serialized block to 4,000,000 bytes** even
when BCH consensus allows more. Start BCHN with `-blockmaxsize=3900000` or
lower; Miningcore checks the effective `miningblocksizelimit` and refuses
direct mining if it is higher. The 100,000-byte margin covers the coinbase,
fees and output overhead. BCHN's default is not acceptable here;
do not also set `-percentblockmaxsize`. This may forgo fees. Do not substitute
Bitcoin weight limits, witness commitments or a BIP54 tag. If templates fail,
check node identity, synchronization, sizes, fee amounts and script length;
stop admission rather than switching networks or paying a fallback address.

Before enabling direct mining, qualify a near-limit **solved block** using
the [large-block lab cases](../scripts/test-lab/README.md#bitcoin-cash-direct-solo).
Older builds, including v0.4.0-rc.3, encode solved blocks using space on the
thread stack proportional to the block size. The process can exit before
submission or recovery recording. This shared encoder also affects custodial
and merged Bitcoin-family jobs. Use a build with the encoder fix; increasing
the service stack size is not a portable safeguard or a substitute for testing.

For direct BCH, configure `maxActiveJobs` in the range 1–64 and at least one
periodic refresh (`blockRefreshInterval` in milliseconds or
`jobRebroadcastTimeout` in seconds), at most 60 seconds. A missing template
does not invalidate a previously issued job or turn an honest proof into a
ban. New BCH direct logins receive `work temporarily unavailable` until a
fresh node/template check succeeds; they are not authorized against the
retained job. A temporary refusal on an existing session preserves the old
finder and jobs. VarDiff waits for verified work. Only a successful new
authorization switches the finder and invalidates the old generation.

Startup and settlement look up reserved blocks before replay. Allow
`getblock(hash, 1)` and `getrawtransaction(txid, true, hash)` on the pool's
private BCHN RPC endpoint. The second call decodes only the first transaction
in that block; it does not require a global transaction index. Keep block
bodies available for reconciliation, including inactive branches. A transaction
lookup error (even `-5`) is **not** evidence that the block is missing.

An inconclusive pass logs a warning with operation
`BitcoinPayoutHandler.ResolveCashAsync` and stage `Unavailable`. Check RPC
permissions, node sync, pruning and block availability if it persists. During
a reorg the two reads can disagree; let the next pass verify them together.
Active block and transaction depths must be equal positive integers. An
inactive block requires block depth `-1`, a false `in_active_chain` flag
and integer transaction depth `0`. A missing or inconsistent count
does not establish an orphan. For a quarantine, the error log and admin
notification identify the pool and ledger block ID. Do not pay the finder
from the wallet or resubmit manually.

A verified inactive block stays under reorg monitoring without resubmission. An unknown
hash (`-5`) or BCHN's exact missing-body reply (`-1`, `Block not found on disk`)
can justify retrying the original bytes of a prepared or uncertain candidate.
Other `-1` replies and incomplete data do not establish rejection. Before
qualifying a successor, run the header-only regtest to check the error contract
and both lost-reply scenarios to exclude repeat submissions of known blocks.
If the body is still missing after at least three attempts and 30 minutes, automatic replay
stops for manual reconciliation without an extra submission. A quarantined
candidate is not proof of rejection. Preserve the original ledger, payload
and journal. Check the hash, height, chain membership and ordered coinbase
outputs on an independent, synchronised BCHN node with full block data. Keep
the case on hold if evidence is missing or contradictory; do not reset the
attempt counter, blindly resubmit, or send a replacement wallet payment.
Missing terminal evidence rotates the scan without changing settlement.

## Cutover and rollback

1. Stop new jobs and all writers, including remote payout and recovery
   processes. Back up configuration, database, wallet, keys and every journal,
   archive and recovery manifest. Prove a restore in isolation. Inventory
   pending and disputed blocks, balances, payments, open sends, unimported
   receipts and operator holds. Reconcile any uncertain outcome before resuming.
   Include the separate `shareRecoveryStateDirectory` and its terminal
   anchors. Restore configuration and journal at their original paths in
   isolation, inspect the restored wallet's ownership and transaction history,
   and compare exact block bytes, outputs and ledger totals to the inventory.
   A successful logical restore does not authorize journal import on a new
   ledger. Follow the [logical restore procedure](database.md#payout-recovery-after-a-logical-restore)
   and [journal import safeguards](database.md#inspect-and-import-a-recovery-journal).
   A matching block hash with different direct evidence is a conflict, not
   a successful replay. Keep the source, marker and original ledger intact;
   stop competing writers, reconcile the discrepancy and retry only on the
   verified destination. Never edit a journal to make a check pass.
   A committed import marker alone is not permission to archive a journal:
   before retirement the original direct block rows and immutable finder,
   recipient and payload evidence must still match. If a partial restore
   removed or altered a row, preserve the journal for explicit reconciliation.
2. Follow the [database procedure](database.md) with the actual application
   role, including schema privilege checks. A clean install uses the current
   schema; for an upgrade follow the existing
   [direct migration and startup preflight](bitcoin-direct-solo.md#database-migration)
   with the candidate's `add_bitcoin_direct_solo.sql`. No new BCH tables.
   Test startup with listeners isolated and wallet sends paused. Do not grant
   superuser or schema ownership to work around a failed preflight.
   For [audited owner recovery](database.md#recover-payout-manager-ownership-safely)
   with wallet control installed, also verify the dedicated recovery login
   has USAGE on `miningcore_payout_control` and SELECT on its `state` and
   `batches` tables. Missing read access blocks recovery. Do not delete the
   owner marker. Confirm the old process and backend are gone and reconcile
   every open wallet batch first.
3. Preserve the pool ID, chain, ledger, historical wallet access and payout
   terms. Never reuse an ID on another network. Rehearse on a disposable
   copy first. Verify a decoded SV1 job using the subscription extranonce,
   miner extranonce and both coinbase fragments. Compare every script with
   BCHN `validateaddress`, each amount with the template and the Merkle root
   with the submitted header. Check two miners and reconnect before opening
   the listener. A Bitaxe Gamma needs firmware that preserves the full login.
   AxeOS may show BTC, no address, 0% or a reward warning for BCH scripts;
   these labels and missing BIP54 are not proof of who receives the reward.
4. After independent financial and BCH consensus sign-off and separate
   deployment approval, restrict the first mainnet trial to known miners.
   Verify the serialized coinbase starts with the minimally encoded template
   height. Regtest acceptance alone does not establish this. Stop intake on
   any mismatch and preserve the original evidence. Before widening access,
   monitor each block's `settlementMode`, finder, gross satoshis and outputs.
   Check the canonical block and coinbase with BCHN. Direct BCH confirmation
   requires at least 101 confirmations (100 blocks after the find), or the
   configured minimum if higher. Monitor reorgs. Old custodial blocks and
   unpaid balances still require their original wallet path. For each
   historical payee match the pre-send liability to the destination script,
   wallet output, ledger debit and remaining balance, including any fractional
   remainder. Account for the original fee policy and any intervening credits.
   Repeat after restart. A matching batch total can hide a misallocation;
   an active fee recipient can have a debit without a public payment row. New
   `coinbase-direct` outputs must not create ordinary credits, debits,
   payment records or wallet sends. Never send a compensating payment
   merely because a miner's wallet shows an immature or missing output.
5. For a rollback, stop intake and all writers again. Account for every
   durable candidate, journal and wallet outcome; preserve exact bytes and
   resolve any quarantine before resuming affected payouts. Missing BCHN
   evidence is retried; a contradictory height, coinbase ID or ordered output
   set requires independent comparison against the original block and ledger.
   Set the flag
   to false **only for future work** on a BCH-direct-aware binary. Verify
   both modes across restart. Do not rewrite history or downgrade to a
   binary unable to understand the direct records. An empty database queue
   is not proof that all external journals and outstanding sends are clear.

See the [isolated lab instructions](../scripts/test-lab/README.md#bitcoin-cash-direct-solo)
for the independent wallet, wrong-daemon, restart and chain tests.
