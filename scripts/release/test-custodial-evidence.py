#!/usr/bin/env python3
"""Check VSTest evidence for each PostgreSQL compatibility lane."""

import argparse
from collections import Counter
import unittest
import xml.etree.ElementTree as ET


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
    rows = root.findall('./{*}Results/{*}UnitTestResult')
    counts = Counter(row.get('testName') for row in rows)
    problems = [f'{name}: expected once, found {counts[name]}' for name in REQUIRED if counts[name] != 1]
    for row in rows:
        if row.get('outcome') != 'Passed' or not row.get('testName'):
            problems.append(f"{row.get('testName')}: {row.get('outcome')}")
    if problems:
        raise ValueError('Custodial evidence incomplete: ' + '; '.join(problems))
    return len(rows)


class EvidenceTests(unittest.TestCase):
    def fixture(self):
        root = ET.Element('TestRun')
        results = ET.SubElement(root, 'Results')
        for name in REQUIRED:
            ET.SubElement(results, 'UnitTestResult', testName=name, outcome='Passed')
        return root

    def test_additional_cases_must_pass(self):
        root = self.fixture()
        extra = ET.SubElement(root.find('Results'), 'UnitTestResult', testName='FutureCase', outcome='Passed')
        self.assertEqual(len(REQUIRED) + 1, verify(root))
        extra.set('outcome', 'Failed')
        with self.assertRaises(ValueError):
            verify(root)

    def test_each_upgrade_must_pass_once(self):
        for name in UPGRADES:
            for change in ('missing', 'duplicate', 'NotExecuted', 'Failed'):
                with self.subTest(name=name, change=change):
                    root = self.fixture()
                    results = root.find('Results')
                    row = results.find(f"UnitTestResult[@testName='{name}']")
                    if change == 'missing':
                        results.remove(row)
                    elif change == 'duplicate':
                        ET.SubElement(results, 'UnitTestResult', **row.attrib)
                    else:
                        row.set('outcome', change)
                    with self.assertRaisesRegex(ValueError, name):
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
    except ValueError as exc:
        raise SystemExit(str(exc)) from exc
    print(f'{count} results passed, including all {len(REQUIRED)} required custodial cases')
