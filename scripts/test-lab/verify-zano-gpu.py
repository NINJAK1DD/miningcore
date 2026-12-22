#!/usr/bin/env python3
"""Check a dedicated Zano GPU TRX. No hardware is needed for --self-test."""
import argparse
import re
import xml.etree.ElementTree as ET

NAME = 'ZanoGpuMiner_RecordsCanonicalProofsOncePerFinder'
CLASS = 'Miningcore.Tests.Mining.PoolFamilyAssignmentTests'
LINE = re.compile(
    r'(recipient|secondIntegrated): active window processed GPU submissions=([0-9]+), repeated=([0-9]+), stale=([0-9]+), '
    r'canonical=4, injected duplicates refused=4, shutdown=clean')


def verify(root, fork=None):
    # Reject an empty filter, extra runs, a same-name test elsewhere, and
    # diagnostic text printed by anything except this specific test result.
    summary, = root.findall('{*}ResultSummary')
    counters, = summary.findall('{*}Counters')
    if summary.get('outcome') != 'Completed' or any(
            counters.get(k) != '1' for k in ('total', 'executed', 'passed')) or any(
            v != '0' for k, v in counters.attrib.items() if k not in ('total', 'executed', 'passed')):
        raise ValueError('Expected exactly one completed, passed test')
    test, = root.findall('{*}TestDefinitions/{*}UnitTest')
    method, = test.findall('{*}TestMethod')
    execution, = test.findall('{*}Execution')
    result, = root.findall('.//{*}UnitTestResult')
    if (method.get('name') != NAME or method.get('className') != CLASS or
            not test.get('id') or not execution.get('id') or result.get('testId') != test.get('id') or
            result.get('executionId') != execution.get('id') or result.get('testName') != NAME or
            result.get('outcome') != 'Passed'):
        raise ValueError('Expected the passing GPU miner qualification result')
    stdout, = result.findall('{*}Output/{*}StdOut')
    pending = {'recipient', 'secondIntegrated'}
    lines = (stdout.text or '').strip().splitlines()
    if fork is not None:
        tip = {6: 1148, 7: 500149}[fork]
        if not lines or lines[-1] != f'extended: tip={tip}, canonical matured=8, alternative orphaned=1':
            raise ValueError('Missing maturity or competing block evidence for requested fork')
    for line in (lines[:-1] if fork else lines):
        match = LINE.fullmatch(line)
        if not match or match[1] not in pending:
            raise ValueError('Missing, duplicate or malformed GPU session')
        pending.remove(match[1])
        if int(match[2]) != 4 + int(match[3]) + int(match[4]):
            raise ValueError('GPU submission counters do not reconcile')
    if pending:
        raise ValueError('Missing GPU session')
    return lines

def self_test():
    line = ('active window processed GPU submissions=7, repeated=1, stale=2, '
            'canonical=4, injected duplicates refused=4, shutdown=clean')
    sample = f"""<TestRun xmlns="urn:trx"><Results>
      <UnitTestResult testName="{NAME}" outcome="Passed" testId="test" executionId="run">
        <Output><StdOut>recipient: {line}
secondIntegrated: {line}</StdOut></Output></UnitTestResult></Results>
      <TestDefinitions><UnitTest id="test"><Execution id="run"/>
        <TestMethod name="{NAME}" className="{CLASS}"/></UnitTest></TestDefinitions>
      <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0"/></ResultSummary>
      </TestRun>"""
    verify(ET.fromstring(sample))
    for fork, tip in [(6, 1148), (7, 500149)]:
        extra = f'extended: tip={tip}, canonical matured=8, alternative orphaned=1'
        extended = sample.replace('</StdOut>', '\n' + extra + '</StdOut>')
        verify(ET.fromstring(extended), fork)
        for data, requested in [(sample, fork), (extended, None), (extended, 13 - fork),
                                (extended.replace('matured=8', 'matured=7'), fork),
                                (extended.replace('orphaned=1', 'orphaned=0'), fork)]:
            try:
                verify(ET.fromstring(data), requested)
            except ValueError:
                continue
            raise RuntimeError('Invalid extended evidence accepted')
    for before, after in [('Passed', 'NotExecuted'), ('Passed', 'Failed'), ('Completed', 'Aborted'),
                          ('failed="0"', 'failed="1"'), (CLASS, 'Other'), ('executionId="run"', 'executionId="x"'),
                          ('secondIntegrated', 'recipient'), (f'secondIntegrated: {line}', ''),
                          ('active window processed ', ''), ('submissions=7', 'submissions=6'), ('refused=4', 'refused=3'),
                          ('shutdown=clean', 'shutdown=timeout'), ('canonical=4', 'canonical=3')]:
        try:
            verify(ET.fromstring(sample.replace(before, after, 1)))
        except ValueError:
            continue
        raise RuntimeError(f'Fault not detected: {before} -> {after}')
    print('GPU evidence negative fixtures passed')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--self-test', action='store_true')
    parser.add_argument('--extended-fork', type=int, choices=(6, 7))
    parser.add_argument('trx', nargs='?')
    args = parser.parse_args()
    if args.self_test:
        self_test()
    if args.trx:
        try:
            for record in verify(ET.parse(args.trx).getroot(), args.extended_fork):
                print(record)
        except (ValueError, OSError, ET.ParseError) as error:
            parser.error(f'Invalid Zano GPU TRX: {error}')
    elif not args.self_test:
        parser.error('specify --self-test or a TRX file')
