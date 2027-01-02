#!/usr/bin/env python3
"""Fail-closed RC preparation contracts, independent of Python optimisation."""

from collections import Counter
from pathlib import Path
import re
import sys


ROOT = Path(__file__).resolve().parents[2]
BASELINE = ROOT / 'scripts/release/fixtures/v0.4.0-rc.1-legacy-release-anchors.txt'
UPGRADE_ROUTES = ('README.md', 'docs/README.md', 'docs/releases.md', 'docs/database.md',
              'docs/configuration.md', 'docs/operations.md', 'docs/troubleshooting.md', 'scripts/test-lab/README.md')
DOCUMENTS = UPGRADE_ROUTES + (
             'docs/merged-mining-litecoin-dogecoin.md', 'docs/share-relays.md', 'docs/bitcoin-direct-solo.md',
             'docs/upgrade-v0.4.0-rc.1.md', 'docs/bitcoin-minimum-difficulty.md',
             'docs/pps-arithmetic-migration.md',
             'docs/upgrade-v0.4.0-rc.2.md', 'docs/upgrade-v0.4.0-rc.3.md', 'docs/upgrade-v0.4.0-rc.4.md')
STABLE_BOUNDARY = 'The latest stable baseline remains v0.3.0 until a newer stable release is published.'
MERGED_RECORDER = (
    'On a merged recorder that is not the payout owner, set root '
    '`paymentProcessing.enabled: true` and `paymentProcessing.paused: true`. '
    'Keep both pools enabled for accounting. Pooled recorders also need the '
    'approved `persistence.postgres.mergedMiningLedger`.')
NO_SQL = 'No new SQL solely for this upgrade when the v0.3.0 prerequisites are installed.'


def prose(text):
    return ' '.join(re.sub(r'^> ?', '', text, flags=re.MULTILINE).split())


def outside_fences(text, *, operator_prose=False):
    """Keep Markdown lines outside examples; operator gate text must also be visible."""
    fence = None
    comment = False
    for line in text.splitlines():
        if operator_prose and fence is None:
            # Contract instructions in this guide use at most three columns of
            # indentation. Never credit a four-column or tab-indented example.
            if not comment and line.expandtabs(4).startswith('    '):
                yield ''
                continue
            visible = ''
            while line:
                if comment:
                    _, end, line = line.partition('-->')
                    comment = not end
                else:
                    before, start, line = line.partition('<!--')
                    visible += before
                    comment = bool(start)
            line = visible
        marker = re.match(r'^ {0,3}(`{3,}|~{3,})(.*)$', line)
        if marker:
            delimiter, trailing = marker.groups()
            if fence is None:
                fence = (delimiter[0], len(delimiter))
            elif delimiter[0] == fence[0] and len(delimiter) >= fence[1] and not trailing.strip():
                fence = None
            yield ''
        elif fence is None:
            yield line


def headings(text):
    """Read ATX and setext headings, ignoring fenced and indented examples."""
    paragraph = []
    for line in outside_fences(text):
        underline = re.fullmatch(r' {0,3}(=+|-+)[ \t]*', line)
        if underline:
            if paragraph:
                yield ('setext-1' if underline[1].startswith('=') else 'setext-2', ' '.join(paragraph))
            paragraph = []
            continue
        heading = re.match(r'^ {0,3}(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$', line)
        if heading:
            yield heading.groups()
            paragraph = []
        elif not line.strip() or line.startswith(('    ', '\t', '>')):
            paragraph = []
        else:
            paragraph.append(line.strip())


def console_blocks(text, needle):
    return [block for block in re.findall(
        r'^ {0,3}```console\n(.*?)^ {0,3}```[ \t]*$', text, re.MULTILINE | re.DOTALL)
        if needle in block]


def guide_sections(guide, version, require):
    visible = '\n'.join(outside_fences(guide, operator_prose=True))
    sections = re.split(r'^ {0,3}##[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$', visible, flags=re.MULTILINE)
    names = sections[1::2]
    require(len(names) == len(set(names)), f'Duplicate {version} guide section')
    return dict(zip(names, sections[2::2]))


def require_ordered(text, clauses, context, require):
    remaining = prose(text)
    for clause in clauses:
        _, found, rest = remaining.partition(clause)
        require(bool(found), f'{context} missing or out-of-order visible instruction: {clause}')
        if found:
            remaining = rest


def validate_rc4_cutover(section, require):
    # Bind the safety conditions to the action they govern. A later warning
    # cannot make an earlier import or restart safe.
    wallet = '### Choose the wallet safeguard'
    ordered = '### Ordered cutover'
    headings = [line.strip() for line in section.splitlines() if line.strip().startswith('### ')]
    require(headings == [wallet, ordered], 'RC.4 wallet safeguards must precede ordered cutover')
    _, _, body = section.partition(wallet)
    safeguards, _, actions = body.partition(ordered)
    require_ordered(safeguards, (
        'Keep miner ingress closed and prevent wallet sends throughout recovery and settlement.',
        '**Verified RC.2/RC.3 protocol 2:** pause database wallet admission',
        'This pause does not stop allocation or pruning.',
        'Local `paymentProcessing.paused` suspends classification too; it cannot be used to drain outstanding rounds.',
        '**RC.1, older or unverified writers:** require coordinated shutdown and independently verified wallet isolation.',
        'Never rely on a database pause marker these binaries may ignore.',
        'If isolation or safe classification cannot be proven, stay stopped and reconcile offline.',
    ), 'RC.4 wallet safeguards', require)
    steps = (
        ('Freeze intake.', 'Apply the wallet safeguard above.', 'Stop new submissions and relay producers.',
         'Suspend allocation and pruning on every affected ledger;',
         'finish in-flight submissions, flush recorders and preserve every journal.'),
        ('Stop before import.',
         'Stop all writers, including classifiers and allocators.',
         'Verify shutdown, then back up the original ledger, journals and recovery state before any import.',
         'Verify the backup.',
         "Use the original release's offline recovery procedure on the original ledger and configuration "
         'for outstanding journals, including unstamped and version 1 receipts.',
         'Run only the one-shot importer during recovery.'),
        ('Reconcile before settlement.', 'Verify import completion, shares, winning proofs, round cutoffs',
         'scripts/ops/check-ordinary-reward-cutover.sql', 'Pending rows require a drain, not migration.',
         'ambiguous entitlements block automatic settlement.'),
        ('Drain on the original release.', 'Only after reconciliation, allow the original classifier and allocator',
         'Keep ingress closed and wallet sends blocked.', 'Do not run an importer concurrently.',
         'Keep relay producers stopped.', 'Block direct and proxied Stratum access outside the service and verify no connected miners.',
         'Start only the original settlement service under the wallet safeguard above, with local processing active.',
         'Wait for definitive confirmation or orphaning.'),
        ('Stop all writers again.', 'Repeat the inventories with writes stopped.',
         'On any nonzero exit, ambiguous ownership or unexplained difference, stop and reconcile.',
         'Take and verify a final backup'),
        ('Apply the selected plan', 'from the [matrix](#database-migration-matrix)',
         'Do not bypass missing columns, invalid indexes or holds.',
         "Verify the offline import role's [locking and manifest permissions](database.md#upgrade-an-existing-database)."),
        ('Activate together.', 'Never run old and new writers together.',
         '[PPS and custodial relay settings](share-relays.md#required-pps-transport-protection-and-upgrade)',
         'Keep [Zano SOLO-only](zano-solo.md)'),
        ('Verify before reopening.', 'Start with listeners isolated and wallet admission paused.',
         'Verify the service version, database identity, daemon sync, operator permissions, payout ownership,',
         'startup checks and balances against inventory.', 'Test work delivery and accepted shares before reopening traffic.',
         'Verify the isolated relay winner test passed with the deployed terms.',
         'Only an authorized operator may resume wallet admission after reconciliation.'),
    )
    items = re.split(r'^ {0,3}(\d+)\.[ \t]+', actions, flags=re.MULTILINE)
    require(items[1::2] == [str(i) for i in range(1, len(steps) + 1)],
            'RC.4 cutover steps missing, duplicated or out of order')
    for (heading, *clauses), item in zip(steps, items[2::2]):
        instructions = prose(item)
        require(instructions.startswith(f'**{heading}**'), f'RC.4 misplaced cutover step: {heading}')
        require_ordered(instructions, clauses, f'RC.4 {heading}', require)


def validate_rc4(guide, require):
    parts = guide_sections(guide, 'RC.4', require)
    required_sections = ['Before scheduling downtime', 'Database migration matrix', 'Stage and cut over',
                         'Stop and rollback', 'Production soak checklist', 'Release evidence']
    require([name for name in parts if name in required_sections] == required_sections,
            'RC.4 guide sections missing or out of order')
    validate_rc4_cutover(parts.get('Stage and cut over', ''), require)
    matrix_text = parts.get('Database migration matrix', '')
    preamble, header, _ = matrix_text.partition('| Starting state | Required action |')
    require(header and 'Use `psql -X -v ON_ERROR_STOP=1` on the verified database and schema; '
            'add `-1` where prescribed, not around scripts with their own transactions. Stop on any refusal.'
            in prose(preamble), 'RC.4 migration preamble must isolate psql and stop on error')

    def prerequisite(label, clauses):
        bullet = matrix_text.partition(f'- **{label}:**')[2].split('\n- ', 1)[0]
        require_ordered(bullet, clauses, f'RC.4 {label}', require)

    prerequisite('Every pooled LTC/DOGE pair, including mixed or PPS routes', (
        'For both installation and upgrade, first set `miningcore.route_runtime_roles` '
        'to a JSON array of every actual runtime login in the same psql session.',
        'Run `scripts/ops/create-merged-route-control.sql` once for a new control.',
        'For a verified v1 or v2 control on the same ledger use `scripts/ops/upgrade-merged-route-control-v2.sql` '
        'instead as its original DBA owner. Do not reinstall an existing control.',
        'After schema and partition changes, run `--inspect-merged-ledger` against the independently verified payout database.',
        'Set and compare `persistence.postgres.mergedMiningLedger` before activation on pooled relay senders, receivers, '
        'offline importers and any pooled node without a local payout binding.',
        'standalone SOLO/PROP pair with local `paymentProcessing.paused: true`',
        'A database wallet-admission pause with the local processor active does not by itself require this setting.',
        'Live pure SOLO/SOLO is exempt from ledger approval, not route matching.',
        'A mismatch requires investigation, not automatic approval.',
    ))
    prerequisite('Candidate indexes', (
        'every merged route, direct BTC/BCH coinbase SOLO (implicit or explicit BTC, opt-in BCH) and every enabled PPS pool',
        'four valid, ready, unique indexes on the actual `blocks` relation.',
        'expressions and predicates with `add_auxpow_block_idempotency.sql`:',
        '`idx_blocks_auxpow_pool_hash`', '`idx_blocks_auxpow_claim`', '`idx_blocks_merged_parent_pool_hash`',
        '`idx_blocks_bitcoin_direct_pool_hash`', 'Standalone custodial BCH SOLO alone does not require them.',
        'Do not rebuild healthy indexes.', 'rehearse and time the full rebuild', 'with writers stopped',
    ))
    prerequisite('Earlier schemas', (
        'database.md#upgrade-an-existing-database', '`add_payout_manager_ownership.sql` for payouts or offline recovery',
        '`add_share_accounting.sql` for pooled merged or PPS accounting', '`add_pps_arithmetic_version.sql`',
        'even for version 0.', 'Do not opt into an arithmetic change during this cutover.', '`add_pearl_candidates.sql`',
    ))
    prerequisite('Wallet payout managers', (
        'upgrade-v0.4.0-rc.2.md#database-preparation', 'as a separate trusted administrator.',
        'Install `add_wallet_payout_control.sql` only when absent',
        'Upgrade protocol 1 while paused with `upgrade_wallet_payout_control_v2.sql`.',
        'Verify existing protocol 2 rather than reinstalling.', '`add_payout_recovery_audit.sql`',
        'operator-schema-privileges.md', 'Do not elevate the runtime role.',
    ))
    prerequisite('Direct BTC or BCH SOLO', (
        'verify the existing outbox schema and follow [direct migration and preflight](bitcoin-direct-solo.md#database-migration)',
        'with `add_bitcoin_direct_solo.sql` for existing databases. No separate BCH schema.',
        'Keep historical wallet obligations on their original terms.',
        'A separate [BCH cutover](bitcoin-cash-direct-solo.md#cutover-and-rollback) requires BCHN 29.2.0, '
        'prefixed P2PKH CashAddr, verified outputs and explicit `soloCoinbasePayout: true`.',
        'Do not combine a production payout-mode change with this upgrade.',
    ))
    matrix = matrix_text.splitlines()
    for label, action in {
        'Empty database': "Import RC.4's `createdb.sql` once using the [fresh install procedure]"
                          "(database.md#create-and-initialise-the-database). Skip additive upgrade scripts. "
                          "Still provision wallet control, pooled route control and restricted runtime grants where applicable.",
        'Existing RC.2 or RC.3': 'Never rerun `createdb.sql`.',
        'RC.1, v0.3.0 or older': 'First identify missing prerequisites',
        'Interim build': 'Compare columns, indexes, policies and grants with RC.4 on a restore.',
        'BTC, BCH, LTC or DOGE with pool-level payments enabled; every enabled Zano pool':
            'Apply `add_ordinary_reward_policy.sql` as table owner with `-1`.',
        'Every merged LTC/DOGE deployment, including SOLO/SOLO':
            'Apply `add_merged_solo_entitlement.sql` to the blocks table. Never infer historical entitlements from current settings.',
        'Either merged side uses PROP or PPLNS':
            'Also apply `add_merged_winning_share.sql`. No guessed winning UUIDs.',
        'Beam, including mining-only':
            'Apply `add_beam_receipts.sql` using the [Beam receipt procedure](database.md#beam-receipt-storage): '
            'separate trusted administrator, `SET ROLE` to the non-superuser shares owner, then include the script in that session.',
        'Long pooled histories': 'Optional performance indexes: `add_shared_round_indexes.sql`',
    }.items():
        rows = [line for line in matrix if line.startswith(f'| {label} |')]
        require(len(rows) == 1 and rows[0].split('|')[2].strip().startswith(action),
                f'Invalid RC.4 database route: {label}')
        if 'Zano' in label:
            require(len(rows) == 1 and 'Migration does not authorize [Zano ID reuse](zano-solo.md#upgrading-an-existing-installation).' in rows[0],
                    'RC.4 ordinary migration must not authorize Zano ID reuse')
    for section, clauses in {
        'Before scheduling downtime': ('**PPLNSBF:** If `payoutSchemeConfig` contains only `factor`, the finder bonus '
                                       'changes from 0% in RC.3 to 5% in RC.4 even with unchanged configuration.',
                                       'To preserve 0%, set `blockFinderPercentage: 0` explicitly alongside the existing '
                                       'factor in the staged RC.4 configuration.',
                                       'If the entire object was absent, both releases default to 5%. '
                                       'Preserve any explicit percentage.',
                                       'Never run migrations through the active symlink.',
                                       'Verify .NET and ASP.NET Core 10.0.16 or later within .NET 10',
                                       'RestartPreventExitStatus=74 78 150',
                                       '`persistence.postgres.enableLegacyTimestamps` against the existing column types: '
                                       'true for timestamp without time zone, false for timestamptz. Do not convert timestamps.',
                                       'database.md#cross-cluster-release-acceptance',
                                       '**BTC, BCH, LTC and DOGE relays:** [commission custodial reward terms]'
                                       '(share-relays.md#commissioning-custodial-reward-terms) even without PPS.',
                                       'Use bind mode and a distinct random `sharedEncryptionKey` per publisher '
                                       '(at least 32 characters after trimming), matched on every receiver endpoint, including mining-only routes.',
                                       'Keep root `paymentProcessing.enabled` false on the relay-only sender.',
                                       'Match pool-level `paymentProcessing.enabled` to the recorder (true for payable work), '
                                       'along with pool ID, coin, address, scheme, fees and window settings.',
                                       "Do not retain the RC.3 Bitcoin sender example's disabled pool payments for a payable route.",
                                       'For merged LTC/DOGE, including SOLO/SOLO, configure the same enabled `mergedMining` '
                                       'route on the LTC parent on every sender, recorder and payout owner, even on hosts that accept no miners.',
                                       'Match `auxPoolId`, `routeRevision` and `requireAuxAddress`.',
                                       MERGED_RECORDER,
                                       "Test an isolated winning block end to end and verify the recorder's reward terms and finder before admitting miners.",
                                       'For merged routes include a parent win and an auxiliary win; verify both stamps at the payout owner and check for holds.',
                                       '**Zano:** [review every historical ID](zano-solo.md#upgrading-an-existing-installation).',
                                       'RC.4 requires explicit SOLO;',
                                       'Even one unstamped confirmed block can prevent cluster startup despite a clean inventory and successful migration.',
                                       'Disable incompatible pools on every host (`enabled: false` on the pool, not just payment processing).',
                                       'Reserve the old IDs and reconcile liabilities offline.',
                                       'Never convert a pooled ID or backfill terms.',
                                       'For new SOLO work use a fresh pool ID, dedicated wallet, separate cluster, database and recovery directory.',
                                       'an object missing `factor` (including `{}`) used 0 in RC.3 and now defaults to 2.',
                                       'A missing object defaults to factor 2 in both releases.',
                                       'With unpaid work and a nonpositive historical window, stop and reconcile offline before scheduling a drain.',
                                       'Never apply new defaults to past work.',
                                       'RC.4 rejects nonpositive factors, negative recipient percentages or totals above 100%',
                                       'port difficulties outside the coin\'s supported target range.',
                                       'Use plain or declaratively partitioned `shares`, not inheritance children.',
                                       'These are estimates, not deadlines.'),
        'Database migration matrix': ('Reapply the ordinary policy and Beam migrations',),
        'Stop and rollback': ('Stop all writers before rollback.',
                              'Keep verified protocol-2 admission paused.',
                              'enforce coordinated shutdown and independently verified wallet isolation;',
                              'never rely on the pause marker during rollback.',
                              'Do not downgrade a writer with outstanding RC.4 rewards, receipts or holds.',
                              'Reconcile all effects since backup against chain and wallet history before deciding whether a restore is safe.',
                              'Do not drop controls, rewrite journal identities or restore only the database over a newer wallet.',
                              'If compatibility is unproven, remain stopped and repair forward.'),
        'Production soak checklist': ('Start a fresh observation window when RC.4 is deployed.',
                                      'set numeric limits for reject rates, unexplained disconnects, memory growth, submission latency and database disk runway.',
                                      'Review at **72 hours** and again at **seven days**.',
                                      'Never replay a send or release ownership based on a receipt alone.',
                                      '- [ ] Restore a post-migration backup on a separately administered staging PostgreSQL cluster.',
                                      'database.md#cross-cluster-release-acceptance',
                                      'A same-cluster restore is not equivalent.',
                                      '- [ ] Stop promotion on unexplained differences, repeated service failures, lost work, breached limits or unsuccessful recovery.',
                                      'restart the soak after behavior-changing fixes.'),
        'Release evidence': ('on the exact release-preparation commit as landed on `dev`',
                             'all eight standard and five near-limit scenarios',
                             '(merge, squash or rebase) and use that same SHA for qualification and tagging.',
                             'Do not substitute the PR head, a synthetic PR merge or a later branch tip.',
                             'Confirm stable aliases did not move.'),
    }.items():
        instructions = prose(parts.get(section, ''))
        for clause in clauses:
            require(clause in instructions, f'RC.4 {section}: missing visible instruction: {clause}')


def validate(documents, baseline):
    errors = []

    def require(condition, message):
        if not condition:
            errors.append(message)

    expected_assignments = {
        'README.md': Counter({('MININGCORE_VERSION', 'v0.3.0'): 3}),
        'docs/releases.md': Counter({('MININGCORE_VERSION', 'v0.3.0'): 2,
                                     ('NEXT_VERSION', 'v0.4.0-rc.4'): 1,
                                     ('TAG', 'v0.4.0-rc.4'): 1}),
        'docs/database.md': Counter({('MININGCORE_VERSION', 'v0.4.0-rc.1'): 1}),
    }
    for name, expected in expected_assignments.items():
        actual = Counter(re.findall(
            r'^(?:export )?(MININGCORE_VERSION|TAG|NEXT_VERSION)=(\S+)',
            documents[name], re.MULTILINE))
        require(actual == expected, f'{name}: stale, missing or duplicated release assignment')
    for name in ('README.md', 'docs/releases.md'):
        require(STABLE_BOUNDARY in prose(documents[name]), f'{name}: missing stable baseline')

    release = documents['docs/releases.md']
    for name in UPGRADE_ROUTES:
        prefix = {'README.md': 'docs/', 'scripts/test-lab/README.md': '../../docs/'}.get(name, '')
        for version in ('rc.3', 'rc.4'):
            route = re.escape(prefix + f'upgrade-v0.4.0-{version}.md')
            require(re.search(r'\]\(' + route + r'(?:#[\w-]+)?\)', documents[name]), f'{name}: missing {version} upgrade link')
    validate_rc4(documents['docs/upgrade-v0.4.0-rc.4.md'], require)
    # Match the complete logical command, not a filename elsewhere in the block
    # (notably the direct SOLO test -f check before invoking psql).
    for path, target, arguments in (
        ('docs/database.md', '/opt/miningcore/migrations/createdb.sql',
         'miningcore --single-transaction -f {}'),
        ('docs/database.md', 'src/Miningcore/Persistence/Postgres/Scripts/createdb.sql',
         'miningcore --single-transaction -f - < {}'),
        ('docs/database.md', '$MININGCORE_CANDIDATE_DIR/migrations/add_payout_recovery_audit.sql',
         'miningcore -f "{}"'),
        ('docs/database.md', '$MININGCORE_RESTORE_CANDIDATE_DIR/migrations/add_payout_recovery_audit.sql',
         "miningcore_restore_test -c 'SET search_path TO public' -f \"{}\""),
        ('docs/bitcoin-direct-solo.md', '$MININGCORE_CANDIDATE_DIR/migrations/add_bitcoin_direct_solo.sql',
         'miningcore -f "{}"'),
    ):
        blocks = console_blocks(documents[path], target)
        expected = 'sudo -u postgres psql -X -v ON_ERROR_STOP=1 -d ' + arguments.format(target)
        require(len(blocks) == 1 and len(re.findall(r'\bpsql\b', blocks[0])) == 1 and
                expected in (' '.join(line.split()) for line in blocks[0].replace('\\\n', '').splitlines()),
                f'{path}: expected isolated, fail-fast command: {expected}')
    cutover = '[ordered cutover](upgrade-v0.4.0-rc.4.md#ordered-cutover)'
    for path, required, stale in (
        ('docs/releases.md', (
            'RC.4 requires explicit SOLO for Zano.',
            f'**Post-RC.3 upgrade, including LTC/DOGE SOLO/SOLO:** follow the {cutover}',
            f'**Pooled LTC/DOGE upgrade:** for PROP or PPLNS, follow the {cutover}',
            'Record the full SHA of the exact release-preparation commit as landed on `dev`',
        ), ('drain open rounds and old journals', 'pause mining and drain unpaid merged rewards',
            'Then stop all submitting nodes, relay recorders and payout writers')),
        ('docs/database.md', (f'For all merged routes follow the {cutover}',
                              'for every merged route, direct BTC/BCH coinbase SOLO and every enabled PPS pool.',
                              'Only repair missing or incompatible indexes with `add_auxpow_block_idempotency.sql`'),
         ('drain open merged rounds under the old release', 'drain outstanding rewards before cutover')),
        ('docs/share-relays.md', (
            'For merged LTC/DOGE, including SOLO/SOLO, keep the same enabled `mergedMining` route on the LTC parent '
            'on every sender, recorder and payout owner, even if it accepts no miners.',
            'Match `auxPoolId`, `routeRevision` and `requireAuxAddress`.',
            MERGED_RECORDER,
            'Test isolated parent and auxiliary wins and verify the finder and both reward stamps at the payout owner.',
        ), ()),
        ('docs/merged-mining-litecoin-dogecoin.md', (
            'including a payout-only host, enable the same LTC `mergedMining` route.',
            'Match `auxPoolId`, `routeRevision` and `requireAuxAddress`',
            'Set `persistence.postgres.mergedMiningLedger` to that exact value',
            'any pooled node without a local payout binding.',
            'a standalone node with local `paymentProcessing.paused: true`, even without relays.',
            'A database wallet-admission pause alone leaves an active local processor bound.',
            'Live SOLO/SOLO mining needs no new setting.',
        ), ()),
        ('docs/bitcoin-direct-solo.md', (
            'For BTC direct SOLO, whether implicit or explicitly enabled, and for opt-in BCH direct SOLO, '
            'verify all four shared candidate indexes',
            'The outbox migration does not install or repair those indexes.',
        ), ()),
    ):
        visible = prose('\n'.join(outside_fences(documents[path], operator_prose=True)))
        for clause in required:
            require(clause in visible, f'{path}: missing RC.4 guidance: {clause}')
        for clause in stale:
            require(clause not in visible, f'{path}: conflicting RC.4 drain order: {clause}')
    parts = guide_sections(documents['docs/upgrade-v0.4.0-rc.3.md'], 'RC.3', require)
    matrix = parts.get('Pick the right database path', '')
    for label, instructions in {
        'Working RC.2 or post-RC.2 dev build with verified RC.2 schema': (
            'No new database migration from RC.2', 'Do not rerun `createdb.sql`, replay earlier migrations or reinstall wallet control.',
            'Preserve protocol-2 state, role identities, journals and receipts.'),
        'Fresh database': ("Import **RC.3's** `createdb.sql` once.", 'Wallet payout managers also require separate administrator provisioning;'),
        'RC.1, v0.3.0, older or pre-RC.2 interim build': ('upgrade-v0.4.0-rc.2.md#database-preparation',
            'Read RC.2 artifact instructions there as referring to RC.3 files.', 'Do not use the RC.1-only activation block.'),
    }.items():
        rows = [line for line in matrix.splitlines() if line.startswith(f'| {label} |')]
        require(len(rows) == 1 and all(term in rows[0] for term in instructions), f'Invalid RC.3 database route: {label}')
    for section, clauses in {
        'Pick the right database path': ('operator-schema-privileges.md',),
        'Inherited RC.2 prerequisites': ('Verify both .NET and ASP.NET Core 10.0.15 or later within .NET 10',
            'dependency-security.md#published-dependency-and-runtime-acceptance', 'persistence.postgres.enableLegacyTimestamps',
            'true for legacy timestamp without time zone, false for timestamptz.', 'postgres-tls.md',
            'matching random keys of at least 32 characters on both endpoints.', 'Verify native hash support on the target host'),
        'Stage and cut over': ('Complete cross-cluster release acceptance before first production activation.',
            '[separately administered staging-cluster procedure](database.md#cross-cluster-release-acceptance)',
            'Stop and independently verify all database writers and payout-capable processes are stopped',
            'Never run old and new payout owners together.', 'Deploy the same validated binary to all participating nodes while stopped.'),
        'Soak checklist before stable': ('Start a new observation window **when RC.3 is deployed**, not when RC.2 was installed.',
            'A receipt can commit before its wallet-control batch closes.',
            '](emergency-wallet-stop.md#read-only-reconciliation-evidence-report)',
            'A receipt alone is not a reason to replay a send or mark a batch reconciled.',
            'Review at **72 hours** and again at **seven days**.', 'Restore a **post-migration backup** on a separately administered staging PostgreSQL cluster.',
            'database.md#cross-cluster-release-acceptance', 'A same-cluster restore is not equivalent.',
            'Run the suite with disposable PostgreSQL, BTC/LTC/DOGE and the checksum-pinned Knots regtest.',
            'repeat against the selected merge commit before tagging.', 'confirm that stable aliases did not move.'),
    }.items():
        for clause in clauses:
            require(clause in prose(parts.get(section, '')),
                    f'RC.3 {section}: missing visible instruction: {clause} '
                    '(check section, wording and indentation; use at most 3 leading spaces outside code and comments)')
    candidate = documents['docs/upgrade-v0.4.0-rc.2.md']
    for label, instructions in {
        'New empty database': ("Import RC.2's `createdb.sql` once", 'separate administrator installation'),
        'Existing RC.1': ('Never rerun `createdb.sql`', 'Install `add_payout_recovery_audit.sql`',
                         'Then provision wallet control'),
        'v0.3.0 or older': ('Apply only the required prerequisites', 'does **not** exempt'),
        'Interim development installation': ('Preserve audit history', 'protocol-1 control use `upgrade_wallet_payout_control_v2.sql` while paused',
                                            'never replay initial control installation', 'Verify existing protocol-2 owners and grants instead of reinstalling'),
    }.items():
        rows = [line for line in candidate.splitlines() if line.startswith(f'| {label} |')]
        require(len(rows) == 1 and all(term in rows[0] for term in instructions),
                f'RC.2 migration instructions missing or ambiguous: {label}')
    for boundary in ('Install `add_wallet_payout_control.sql` only when the control is absent',
                     'separate trusted administrator with the exact runtime login',
                     'do not grant administrative or operator privileges to the service',
                     'control starts **paused**', 'Never start old and new payout owners together',
                     'Never apply every file in the directory in alphabetical order',
                     'reconcile before deciding whether to restore', 'cross-cluster-release-acceptance'):
        require(boundary in prose(candidate), f'RC.2 safety boundary missing: {boundary}')
    for level, title in headings(release):
        if re.match(r'Unreleased\b', title, re.IGNORECASE):
            require(level == '##' and re.fullmatch(
                r'Unreleased \(after v0\.4\.0-rc\.4\): \S.*', title) is not None,
                f'Invalid next-cycle release heading: {level} {title}')
    for fragment in ('For a stable release, put the version flip in the final release-preparation commit',
                     'so its README and packaged INSTALL.md select that same stable version.',
                     'previous published stable tag\'s README as the runnable fallback.',
                     'Use wording that remains true before and after publication'):
        require(fragment in prose(release), f'Missing stable-release policy: {fragment}')
    tag_blocks = console_blocks(release, 'RELEASE_COMMIT=')
    require(len(tag_blocks) == 1, 'Expected one exact-commit release tagging example')
    if len(tag_blocks) == 1:
        for fragment in ('RELEASE_COMMIT=REPLACE_WITH_REVIEWED_LANDED_SHA',
                         'git merge-base --is-ancestor "$RELEASE_COMMIT" origin/dev',
                         'git tag -s "$NEXT_VERSION" "$RELEASE_COMMIT" -m',
                         'echo "STOP: select the reviewed full commit SHA reachable from origin/dev" >&2\n  false'):
            require(fragment in tag_blocks[0], f'Unsafe release target example: missing {fragment}')
    for fragment in ('If tag creation succeeded and only the push failed',
                     '`git rev-parse "${NEXT_VERSION}^{commit}"` exactly equals the recorded `RELEASE_COMMIT`',
                     'retry only `git push origin "$NEXT_VERSION"`',
                     'Never re-create, move or force-push an existing local or remote release tag.'):
        require(fragment in prose(release), f'Missing safe tag-push recovery guidance: {fragment}')
    require('The cumulative example below deliberately targets v0.4.0-rc.1' in
            prose(documents['docs/database.md']), 'Database example must explain its RC-specific target')
    require('For RC.2, replace the version assignment in that example with `export MININGCORE_VERSION=v0.4.0-rc.2`'
            in prose(documents['docs/database.md']), 'Manual prerequisite example must explain RC.2 selection')
    require('docs/upgrade-v0.4.0-rc.1.md#container-upgrades' in documents['README.md'],
            'README container upgrade warning must link directly to the upgrade path')

    # This baseline is independent of the current headings/aliases, so renaming
    # both together cannot silently change an already published external link.
    expected = [line for line in baseline.splitlines() if line and not line.startswith('#')]
    require(len(expected) == 33 and len(set(expected)) == 33, 'Invalid frozen historical-anchor baseline')
    rc2_aliases = {
        'unreleased-after-v040-rc1-guided-payout-recovery-and-timestamp-setup': 'guided payout recovery and timestamp setup',
        'upcoming-v040-rc2': 'runtime and compatibility',
        'emergency-wallet-control-protocol-2': 'emergency wallet control protocol 2',
        'rc2-payout-pause-deployment-and-rollback-warning': 'payout pause deployment and rollback warning',
    }
    for alias, heading in rc2_aliases.items():
        require(release.count(f'<a id="{alias}"></a>') == 1 and
                f'<a id="{alias}"></a>\n\n## v0.4.0-rc.2: {heading}\n' in release,
                f'Incorrect historical RC.2 anchor: {alias}')
    later_aliases = set(rc2_aliases)
    for rc, titles in {
        3: ('Restricted PostgreSQL operator provisioning', 'Stratum idle-worker diagnostics', 'Stratum peer shutdown'),
        4: ('Beam block submission and login replies', 'Merged-mining reauthorization', 'Custom Bitcoin pools',
            'Miner targets and first work', 'December 2026 security update'),
    }.items():
        for heading in titles:
            alias = f'unreleased-after-v040-rc{rc - 1}-' + heading.lower().replace(' ', '-')
            later_aliases.add(alias)
            require(release.count(f'<a id="{alias}"></a>') == 1 and
                    f'<a id="{alias}"></a>\n\n## v0.4.0-rc.{rc}: {heading}\n' in release,
                    f'Incorrect historical RC.{rc} anchor: {alias}')
    actual = [alias for alias in re.findall(r'^<a id="(unreleased[^"]*)"></a>$', release, re.MULTILINE)
              if alias not in later_aliases]
    require(Counter(actual) == Counter(expected), 'Historical release anchors differ from the frozen baseline')
    pairs = re.findall(r'^<a id="(unreleased[^"]*)"></a>\n\n## v0\.4\.0-rc\.1: (.+)$',
                       release, re.MULTILINE)
    require(len(pairs) == 33, 'Historical anchors must precede their RC.1 headings')
    for alias, heading in pairs:
        suffix = re.sub(r'[^\w\- ]', '', heading.lower()).replace(' ', '-')
        require(alias in (f'unreleased-{suffix}', f'unreleased-after-v030-{suffix}'),
                f'Historical anchor does not match its destination: {alias}')

    upgrade = documents['docs/upgrade-v0.4.0-rc.1.md']
    for prefix in ('| Canonical BTC SOLO,', '| LTC/DOGE merged SOLO/SOLO,'):
        rows = [line for line in upgrade.splitlines() if line.startswith(prefix)]
        require(len(rows) == 1 and rows[0].split('|')[2].strip().startswith(NO_SQL),
                f'Incorrect unchanged SOLO migration row: {prefix}')
    require('plain non-merged PROP/PPLNS/PPLNSBF | No general new SQL migration.' in upgrade,
            'Missing non-merged pooled migration exception')
    require('merged-mining parent/aux accounting on PROP/PPLNS/PPLNSBF even without PPS' in upgrade,
            'Missing precise pooled-merged migration scope')
    for fragment in ('### Monitoring and log consumers', '## Container upgrades',
                     'src/Miningcore/Persistence/Postgres/Scripts/',
                     '`/app/migrations/` and `/app/BUILD-INFO`',
                     'Neither image automatically upgrades the database.',
                     'diagnosticFormatVersion', 'Disconnecting banned address @',
                     'Using PostgreSQL persistence ', 'v0.3.0 upgrade prerequisites'):
        require(fragment in upgrade, f'Upgrade guide is missing: {fragment}')
    require('XBT' not in upgrade, 'Use the distinct BTCB2B chain label in the upgrade guide')
    audit_guide = prose(documents['docs/bitcoin-minimum-difficulty.md'])
    for fragment in ('**The full audit is the default.**',
                     'Never automatically fall back to the shares-only script.',
                     'Their absence alone does not establish eligibility.',
                     '**never** been enabled in this database',
                     'cannot clear missing PPS evidence.',
                     'audit-legacy-settlement-shares.sql'):
        require(fragment in audit_guide, f'Missing historical-audit scope boundary: {fragment}')
    require('a failed full audit must not trigger an automatic fallback.' in prose(upgrade),
            'The RC guide must preserve the full financial audit boundary')
    for name in ('docs/database.md', 'docs/releases.md'):
        require('pps-arithmetic-migration.md#explicit-one-way-activation' in documents[name],
                f'{name}: missing standalone accounting upgrade route')
        require('missing earlier prerequisites' in prose(documents[name]),
                f'{name}: cumulative migration must be scoped to missing prerequisites')
    upgrade_blocks = console_blocks(release, 'MININGCORE_UPGRADE_READY=')
    for name in ('docs/database.md', 'docs/pps-arithmetic-migration.md'):
        migration = '"$MININGCORE_CANDIDATE_DIR/migrations/add_pps_arithmetic_version.sql"'
        preflight = '-f "$MININGCORE_CANDIDATE_DIR/scripts/release/check-pps-arithmetic-ownership.sql" &&'
        blocks = console_blocks(documents[name], migration)
        require(len(blocks) == 1, f'{name}: expected one manual standalone migration command')
        if len(blocks) == 1:
            block = blocks[0]
            require(block.count(preflight) == 1 and block.index(preflight) < block.index(migration),
                    f'{name}: ownership preflight must gate the standalone migration')
            require(len(re.findall(r'\bpsql(?=\s|$)', block)) ==
                    block.count('psql -X -v ON_ERROR_STOP=1') == 2,
                    f'{name}: both manual SQL commands must fail closed and ignore psql startup files')
    source_blocks = console_blocks(release, 'release_source_ref=$(git ls-remote')
    require(len(source_blocks) == 1, 'Expected one independent release-source lookup example')
    if len(source_blocks) == 1:
        for fragment in ('MININGCORE_EXPECTED_SOURCE_COMMIT=\n',
                         'git ls-remote --exit-code --tags https://github.com/NINJAK1DD/miningcore.git',
                         '"refs/tags/${MININGCORE_VERSION}^{}") &&',
                         'test "$(printf \'%s\\n\' "$release_source_ref" | cut -f2)" = "refs/tags/${MININGCORE_VERSION}^{}" &&',
                         'printf \'%s\\n\' "$release_source_sha" | grep -Eqx \'[0-9a-f]{40}([0-9a-f]{24})?\'; then',
                         'MININGCORE_EXPECTED_SOURCE_COMMIT=$release_source_sha',
                         'Do not substitute BUILD-INFO.', '  false\nfi'):
            require(fragment in source_blocks[0], f'Missing fail-closed source lookup: {fragment}')
    require('This lookup trusts GitHub over TLS; it is not signature verification.' in prose(release),
            'The release-source lookup must explain its trust boundary')
    require(len(upgrade_blocks) == 1, 'Expected one explicitly selected archive upgrade example')
    if len(upgrade_blocks) == 1:
        require('[[' not in upgrade_blocks[0] and
                "grep -Eqx '[0-9a-f]{40}([0-9a-f]{24})?'" in upgrade_blocks[0],
                'The archive source-SHA check must not require Bash syntax')
        require(upgrade_blocks[0].count('pps-arithmetic)') == 2 and
                upgrade_blocks[0].count('cumulative)') == 2,
                'Selected-file checks and migration execution must both handle the reviewed plans')
        for fragment in ('${MININGCORE_MIGRATION_PLAN:-}', 'none) return 0',
                         'elif [ "${MININGCORE_VERSION:-}" != v0.4.0-rc.1 ]; then',
                         'test -r "$release_dir/scripts/release/check-share-owner.sql" || return',
                         'test -r "$release_dir/scripts/release/check-pps-arithmetic-ownership.sql" || return',
                         'pps-arithmetic)', 'cumulative)', '*) return 1',
                         'unset MININGCORE_MIGRATION_PLAN',
                         'report_upgrade_stop()', 'return 1\n}',
                         'Failed step: %s', 'Service: %s', 'Schema: %s',
                         'docs/troubleshooting.md#when-an-rc1-upgrade-stops',
                         'upgrade_backup_dir=$(mktemp -d "$HOME/miningcore-before-${MININGCORE_VERSION}.XXXXXXXX")',
                         '(set -C; sudo -u postgres pg_dump -Fc -d miningcore > "$upgrade_backup")',
                         'test "$recorded_version" = "$MININGCORE_VERSION"',
                         'test "$recorded_target" = "Ubuntu $MININGCORE_UBUNTU x64"',
                         'test "$recorded_commit" = "$MININGCORE_EXPECTED_SOURCE_COMMIT"',
                         'test "$candidate_version_line" = "${MININGCORE_VERSION#v} [$MININGCORE_EXPECTED_SOURCE_COMMIT]"',
                         '"$release_dir/scripts/release/check-pps-arithmetic-ownership.sql" &&',
                         '"$release_dir/scripts/release/check-share-owner.sql" &&',
                         '"$release_dir/migrations/add_pps_arithmetic_version.sql"',
                         'apply_selected_migrations &&'):
            require(fragment in upgrade_blocks[0], f'Missing guarded upgrade route: {fragment}')
        for filename in ('add_pps_arithmetic_version.sql', 'add_auxpow_block_idempotency.sql',
                         'add_payout_manager_ownership.sql', 'add_share_accounting.sql'):
            require(f'test -r "$release_dir/migrations/{filename}"' in upgrade_blocks[0],
                    f'Selected migration inventory must check {filename} before shutdown')
    troubleshooting = documents['docs/troubleshooting.md']
    require('## When an RC.1 upgrade stops' in troubleshooting,
            'Missing operator upgrade-stop entry point')
    if len(upgrade_blocks) == 1:
        steps = set(re.findall(r'miningcore_upgrade_step=([a-z-]+)', upgrade_blocks[0]))
        require(bool(steps) and all(f'`{step}`' in troubleshooting for step in steps),
                'Every reported upgrade step must have troubleshooting guidance')
    for name in ('docs/releases.md', 'docs/upgrade-v0.4.0-rc.1.md', 'docs/database.md'):
        require('troubleshooting.md#when-an-rc1-upgrade-stops' in documents[name],
                f'{name}: missing operator recovery reference')
    for fragment in ('Do not then replay the upgrade migrations.',
                     'Never rerun `createdb.sql`.',
                     'published stable v0.3.0', 'version 0'):
        require(fragment in prose(documents['docs/database.md']),
                f'Missing new-install versus upgrade boundary: {fragment}')
    require('https://github.com/NINJAK1DD/miningcore/blob/dd86092d2616b5ad7023382e1bdd95b59bfa548a/docs/releases.md#upgrade-or-roll-back' in release,
            'The stable v0.3.0 upgrade route must link to its immutable release runbook')
    require('only for v0.4.0-rc.1 archives' in prose(release),
            'The guarded candidate upgrade must be explicitly scoped to RC.1 archives')
    cumulative = console_blocks(documents['docs/database.md'],
                                '"$MININGCORE_CANDIDATE_DIR/migrations/add_auxpow_block_idempotency.sql"')
    require(len(cumulative) == 1, 'Expected one manual cumulative migration command')
    if len(cumulative) == 1:
        require(len(re.findall(r'\bpsql(?=\s|$)', cumulative[0])) ==
                cumulative[0].count('psql -X -v ON_ERROR_STOP=1') == 4,
                'All four manual cumulative SQL commands must fail closed and ignore psql startup files')
        for filename in ('scripts/release/check-share-owner.sql',
                         'migrations/add_auxpow_block_idempotency.sql',
                         'migrations/add_payout_manager_ownership.sql'):
            require(f'-f "$MININGCORE_CANDIDATE_DIR/{filename}" &&' in cumulative[0],
                    f'Manual cumulative migration must fail closed after {filename}')
        require('check-share-owner.sql' in cumulative[0] and
                cumulative[0].index('check-share-owner.sql') < cumulative[0].index('add_auxpow_block_idempotency.sql'),
                'Manual cumulative ownership preflight must precede migrations')
    extraction = console_blocks(upgrade, 'extract_candidate_sql()')
    require(len(extraction) == 1, 'Expected one stopped-container SQL extraction example')
    if len(extraction) == 1:
        for fragment in ('docker create --network none "$image"',
                         'docker rm -v "$container"', '"$container:/app/migrations"',
                         '"$container:/app/BUILD-INFO"', '"$container:/app/scripts/release"', 'rc=$?',
                         'trap cleanup_candidate EXIT', 'exit "$rc"'):
            require(fragment in extraction[0], f'Unsafe SQL extraction example: missing {fragment}')
        require('Candidate extraction directory (may be incomplete):' in extraction[0],
                'SQL extraction must identify partial-copy output')
    require('The function calls `docker` directly:' in prose(upgrade),
            'SQL extraction must explain Docker access requirements')
    container = release.split('## Use the GitHub Container Registry image\n', 1)
    require(len(container) == 2 and 'new container installation only' in container[1],
            'Container installation must warn existing operators not to overwrite state')
    return errors


def main():
    documents = {name: (ROOT / name).read_text(encoding='utf-8') for name in DOCUMENTS}
    errors = validate(documents, BASELINE.read_text(encoding='utf-8'))
    if errors:
        print('\n'.join(errors), file=sys.stderr)
        return 1
    print('Release preparation contracts passed (stable defaults, next-cycle notes, frozen anchors and migration rows)')
    return 0


if __name__ == '__main__':
    sys.exit(main())
