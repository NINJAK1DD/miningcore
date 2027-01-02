#!/usr/bin/env python3
"""Check VSTest evidence for each PostgreSQL compatibility lane."""

import argparse
from collections import Counter
import unittest
import xml.etree.ElementTree as ET

from trx_evidence import NS, read_observed

TEST_CLASS = 'Miningcore.Tests.Payments.WalletPayoutControlIntegrationTests'
UPGRADES = (
    'CustodialPolicy_Upgrade_DirectSoloOutboxDoesNotReplaceCandidateIndexes',
    'CustodialPolicy_Upgrade_StandaloneMergedLedgerDistinguishesLocalPauseFromWalletPause',
    'CustodialPolicy_Upgrade_PayoutOnlyOwnerRequiresMatchingSoloRouteForBothWinners',
)
REQUIRED = (
    'CustodialPolicy_PendingTransitionSurvivesRestart',
    'CustodialPolicy_RetryCannotStrandEarlierWinner',
    'CustodialPolicy_LateSharedCreditBlocksWallet',
    'CustodialPolicy_ProducerJournalRoundTrip',
    'CustodialPolicy_RecoveryIsolatesForeignRoutes',
    'CustodialPolicy_ForeignMergedStampHoldsOnlyDependentRewards',
    'CustodialPolicy_ValidatesIndexAndPaidHistory',
    'CustodialPolicy_ExampleRelayPreservesDisputes',
    'CustodialPolicy_RelayFailureIsolation',
    'CustodialPolicy_RelayReviewAndPublicHistory',
    'CustodialPolicy_SharedHistoryUsesBothBounds',
    'CustodialPolicy_DuplicateHeightCannotPayTwice',
    'CustodialPolicy_RecoveryRejectsUnknownAndChangedTermsBeforeWriting',
    'CustodialPolicy_MergedPairBindsBothSidesAndWallet',
    *UPGRADES,
)


def verify(root):
    observed = read_observed(root)
    if observed['NotExecuted']:
        raise ValueError(f"Skipped custodial cases: {list(observed['NotExecuted'])}")
    passed = observed['Passed']
    names = Counter()
    for (_, _, name), count in passed.items():
        names[name] += count
    invalid = [name for name in REQUIRED
               if names[name] != 1 or passed[TEST_CLASS, name, name] != 1]
    if invalid:
        raise ValueError(f'Missing, repeated or misidentified custodial cases: {invalid}')
    return sum(passed.values())


class EvidenceTests(unittest.TestCase):
    def fixture(self, names=REQUIRED):
        root = ET.Element(NS + 'TestRun')
        results = ET.SubElement(root, NS + 'Results')
        definitions = ET.SubElement(root, NS + 'TestDefinitions')
        for index, name in enumerate(names):
            test_id, execution = f'test-{index}', f'run-{index}'
            ET.SubElement(results, NS + 'UnitTestResult', testId=test_id, executionId=execution,
                          testName=name, outcome='Passed')
            definition = ET.SubElement(definitions, NS + 'UnitTest', id=test_id)
            ET.SubElement(definition, NS + 'Execution', id=execution)
            ET.SubElement(definition, NS + 'TestMethod', className=TEST_CLASS, name=name)
        summary = ET.SubElement(root, NS + 'ResultSummary', outcome='Completed')
        count = str(len(names))
        ET.SubElement(summary, NS + 'Counters', total=count, executed=count, passed=count, failed='0')
        return root

    def test_required_and_additional_cases(self):
        self.assertEqual(17, verify(self.fixture()))
        root = self.fixture((*REQUIRED, 'FutureCase'))
        self.assertEqual(18, verify(root))
        root.find(NS + 'Results')[-1].set('outcome', 'Failed')
        with self.assertRaises(ValueError):
            verify(root)

    def test_each_required_case_must_pass_once(self):
        for index, name in enumerate(REQUIRED):
            for change in ('missing', 'duplicate', 'NotExecuted', 'Failed', 'Unknown'):
                with self.subTest(name=name, change=change):
                    if change == 'missing':
                        root = self.fixture(REQUIRED[:index] + REQUIRED[index + 1:])
                    elif change == 'duplicate':
                        root = self.fixture((*REQUIRED, name))
                    else:
                        root = self.fixture()
                        root.find(NS + 'Results')[index].set('outcome', change)
                        if change == 'NotExecuted':
                            counters = root.find(NS + 'ResultSummary/' + NS + 'Counters')
                            for field in ('passed', 'executed'):
                                counters.set(field, str(len(REQUIRED) - 1))
                    with self.assertRaisesRegex(ValueError, name):
                        verify(root)

    def test_contradictory_summary_or_counters(self):
        for field, value in (('outcome', 'Aborted'), ('failed', '1'), ('total', '16'),
                             ('passed', '18'), ('executed', '0'), ('aborted', '1'), ('notExecuted', '1')):
            root = self.fixture()
            summary = root.find(NS + 'ResultSummary')
            (summary if field == 'outcome' else summary.find(NS + 'Counters')).set(field, value)
            with self.subTest(field=field), self.assertRaises(ValueError):
                verify(root)

    def test_missing_or_ambiguous_run_metadata(self):
        for field in ('ResultSummary', 'Counters', 'Results', 'TestDefinitions'):
            for change in ('remove', 'duplicate'):
                root = self.fixture()
                parent = root.find(NS + 'ResultSummary') if field == 'Counters' else root
                element = parent.find(NS + field)
                if change == 'remove':
                    parent.remove(element)
                else:
                    parent.append(element)
                with self.subTest(field=field, change=change), self.assertRaises(ValueError):
                    verify(root)

    def test_definition_and_execution_identity(self):
        for change in ('missing', 'duplicate', 'className', 'name', 'executionId', 'wrong-definition'):
            root = self.fixture()
            definitions = root.find(NS + 'TestDefinitions')
            rows = root.find(NS + 'Results')
            if change == 'missing':
                definitions.remove(definitions[0])
            elif change == 'duplicate':
                definitions[1].set('id', definitions[0].get('id'))
            elif change in ('className', 'name'):
                definitions[0].find(NS + 'TestMethod').set(change, 'Unrelated')
            elif change == 'executionId':
                rows[1].set('executionId', rows[0].get('executionId'))
            else:
                definitions[0].find(NS + 'Execution').set('id', rows[1].get('executionId'))
            with self.subTest(change=change), self.assertRaises(ValueError):
                verify(root)

    def test_nested_results_are_unsupported(self):
        for outcome in ('Failed', 'Passed'):
            root = self.fixture()
            inner = ET.SubElement(root.find(NS + 'Results')[0], NS + 'InnerResults')
            ET.SubElement(inner, NS + 'UnitTestResult', outcome=outcome, testName='Child')
            with self.subTest(outcome=outcome), self.assertRaisesRegex(ValueError, 'nested'):
                verify(root)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--self-test', action='store_true')
    parser.add_argument('trx')
    args = parser.parse_args()
    if args.self_test:
        suite = unittest.defaultTestLoader.loadTestsFromTestCase(EvidenceTests)
        if not unittest.TextTestRunner().run(suite).wasSuccessful():
            raise SystemExit(1)
    try:
        count = verify(ET.parse(args.trx).getroot())
    except (ValueError, ET.ParseError) as exc:
        raise SystemExit(str(exc)) from exc
    print(f'{count} results passed, including all {len(REQUIRED)} required custodial cases')
