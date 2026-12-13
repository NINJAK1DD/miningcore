#!/usr/bin/env python3
"""Select the slow Linux payout tests and require each to pass exactly once."""

import argparse
from pathlib import Path
import xml.etree.ElementTree as ET


TEST_CLASS = 'Miningcore.Tests.Payments.WalletPayoutControlIntegrationTests'
METHODS = (
    'ExtendedPausedRelay_PersistsPpsAndMonitorsBoundedQueuesAndBacklog',
    'PpsCapacity_Sustains1000PerSecondAndRecovers10000ShareBurst',
    'PpsRelayCapacity_Sustains1000PerSecondAndRecovers10000ShareBurst',
    'LargePausedBacklog_RestartsBetweenMaturityWavesWithoutDuplicateAllocationOrPayment',
    'MixedLocalPauseProcesses_ShareWalletAndDatabaseWithoutSharingOwnership',
)


def verify_results(path):
    # VSTest can succeed when a fixture skips or a filter matches nothing.
    results = ET.parse(path).findall('./{*}Results/{*}UnitTestResult')
    expected = sorted((method, 'Passed') for method in METHODS)
    actual = sorted((result.get('testName', '').removeprefix(TEST_CLASS + '.'), result.get('outcome', ''))
                    for result in results)
    if actual != expected:
        raise SystemExit(f'Expected {expected}, got {actual}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('--include', action='store_true')
    mode.add_argument('--exclude', action='store_true')
    mode.add_argument('--verify', type=Path, metavar='TRX')
    args = parser.parse_args()
    if args.verify:
        verify_results(args.verify)
        return

    separator, operator = ('|', '=') if args.include else ('&', '!=')
    print(separator.join(f'FullyQualifiedName{operator}{TEST_CLASS}.{method}' for method in METHODS))


if __name__ == '__main__':
    main()
