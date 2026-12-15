#!/usr/bin/env python3
"""Run bounded independent Zano mining and recovery rehearsals on a private TESTNET."""
import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

LAB = Path(__file__).resolve().parent
REPO = LAB.parents[1]
OUT = REPO / 'build/test-lab/334'
sys.path.insert(0, str(LAB / 'wallet-fixtures'))
import zano_hf7 as seed

CPU = 'ZanoTestnetMiner_BindsWorkToManagerAndSubmitsNativeCandidates'
WALLET = 'LiveWalletCompatibility_PauseSuccessAndLostSubmissionPreserveAccounting'
WALLET_FILTER = 'FullyQualifiedName~ZanoTestnetMiner|(FullyQualifiedName~LiveWalletCompatibility&DisplayName~zano)'


def verify_wallet(root, tip):
    summary, = root.findall('{*}ResultSummary')
    counters, = summary.findall('{*}Counters')
    required = {'total', 'executed', 'passed'}
    seed.require(summary.get('outcome') == 'Completed' and all(counters.get(k) == '3' for k in required)
                 and all(v == '0' for k, v in counters.attrib.items() if k not in required), 'Incomplete wallet run')
    definitions = root.findall('{*}TestDefinitions/{*}UnitTest')
    results = root.findall('.//{*}UnitTestResult')
    seed.require(len(definitions) == len(results) == 3, 'Unexpected test count')
    pending = {}
    for test in definitions:
        execution, = test.findall('{*}Execution')
        method, = test.findall('{*}TestMethod')
        key = (test.get('id'), execution.get('id'))
        seed.require(all(key) and key not in pending, 'Duplicate or missing test identity')
        pending[key] = (method.get('name'), method.get('className'))
    seen = set()
    for test in results:
        identity = pending.pop((test.get('testId'), test.get('executionId')), None)
        name = test.get('testName')
        seed.require(test.get('outcome') == 'Passed' and identity and name not in seen, 'Unverified wallet case')
        seen.add(name)
        stdout, = test.findall('{*}Output/{*}StdOut')
        lines = (stdout.text or '').strip().splitlines()
        if name == CPU:
            seed.require(identity == (CPU, 'Miningcore.Tests.Mining.PoolFamilyAssignmentTests')
                         and lines == [f'extended: CPU initial tip={tip}, canonical V1/V2=2'], 'Wrong CPU evidence')
            continue
        cancel = name.endswith('cancel: True)')
        receipts = 1 if cancel else 31
        target = f'{WALLET}(coin: "zano", handlerType: typeof(Miningcore.Blockchain.Zano.ZanoPayoutHandler), cancel: {cancel})'
        seed.require(identity == (WALLET, 'Miningcore.Tests.Payments.WalletPayoutControlIntegrationTests')
                     and name == target and [x for x in lines if x.startswith('extended:')] == [
                         f'extended: receipts={receipts}, wallet matches=2, sends=2, outstanding=1, takeover refused'],
                     'Missing wallet reconciliation evidence')


def sha(path):
    with path.open('rb') as binary:
        return hashlib.file_digest(binary, 'sha256').hexdigest()


def read(*cmd):
    return subprocess.check_output(cmd, text=True, cwd=REPO).strip()


def identity(root):
    seed.require(not read('git', 'status', '--porcelain'), 'Use a clean checkout')
    build = REPO / 'src/Miningcore.Tests/bin/Debug/net10.0'
    digests = seed.binaries(root)
    for filename in ['Miningcore.Tests.dll', 'Miningcore.dll', 'libzanonote.so', 'libprogpowz.so']:
        digests[filename] = sha(build / filename)
    digests['rigel'] = sha(OUT / 'rigel-1.23.2-linux/rigel')
    return dict(commit=read('git', 'rev-parse', 'HEAD'), upstream=seed.REVISION, sha256=digests,
                gpu=read('nvidia-smi', '-i', '0', '--query-gpu=name,driver_version', '--format=csv,noheader'))


def run(root, fork, windows, prepare_hours):
    tip = seed.LAB_TIP if fork == 7 else 1080
    info = identity(root)
    if fork == 7:
        directory = seed.private_seed(root)
        if prepare_hours and not (directory / 'complete.json').exists():
            subprocess.run([sys.executable, '-B', LAB / 'wallet-fixtures/zano_hf7.py', '--root', root,
                            '--hours', str(prepare_hours)], cwd=REPO, check=True)
        seed.require((directory / 'complete.json').is_file(), 'Finish TESTNET prefix before HF7 qualification')
        seed.require(not (directory / 'STOP').exists(), 'Qualification stopped by operator')
    start = time.monotonic()
    report = dict(**info, network='private TESTNET', genesis=seed.GENESIS, fork=fork,
                  initialTip=tip, startedUtc=time.strftime('%FT%TZ', time.gmtime()), tests=[])
    folder = Path(tempfile.mkdtemp(dir=OUT, prefix=f'hf{fork}-'))
    print('Private evidence:', folder, flush=True)
    env = {k: v for k, v in os.environ.items() if not k.startswith(('MININGCORE_', 'PG'))}
    env.update(MININGCORE_ZANO_LAB_HEIGHT=str(tip), MININGCORE_ZANO_LAB_EXTENDED='1', PYTHONDONTWRITEBYTECODE='1')
    fixture = [sys.executable, LAB / 'with-wallets.py', '--root', root, '--zano-mining-only', '--']
    for index in range(windows + 1):
        gpu = index < windows
        name = f'gpu-{index+1}' if gpu else 'wallet'
        seed.require(shutil.disk_usage(root).free > 20 * 1024**3, 'Insufficient free space')
        seed.require(identity(root) == info, 'Build or lab identity changed')
        if gpu:
            seed.require(not read('nvidia-smi', '-i', '0', '--query-compute-apps=pid', '--format=csv,noheader'),
                         'Device 0 is busy')
        trx = folder / (name + '.trx')
        command = ['bash', LAB / 'with-postgres.sh', 'dotnet', 'test', 'src/Miningcore.Tests',
                   '--no-build', '--no-restore', '--filter', 'FullyQualifiedName~ZanoGpuMiner' if gpu else WALLET_FILTER,
                   '--results-directory', folder, '--logger', 'trx;LogFileName=' + trx.name]
        if not gpu:
            command = ['bash', '-c', 'export MININGCORE_TEST_WALLET_MANIFEST="$MININGCORE_ZANO_LAB"; exec "$@"',
                       'wallet', *command]
        began = time.monotonic()
        print('Running', name, flush=True)
        with (folder / (name + '.log')).open('x') as log:
            subprocess.run(fixture + command, cwd=REPO, check=True, stdout=log, stderr=subprocess.STDOUT,
                           env=dict(env, MININGCORE_ZANO_GPU_LAB='1' if gpu else '0'))
        if gpu:
            evidence = read(sys.executable, LAB / 'verify-zano-gpu.py', '--extended-fork', str(fork), trx).splitlines()
        else:
            verify_wallet(ET.parse(trx).getroot(), tip)
            evidence = ['CPU V1/V2', '31 standard receipts + dropped reply', '1 integrated receipt + cancelled reply',
                        'per wallet case: two history matches, one outstanding batch, takeover refused']
        report['tests'].append(dict(name=name, seconds=round(time.monotonic() - began, 2),
                                    finalTip=tip + (68 if gpu else 2), trxSha256=sha(trx), evidence=evidence))
        print(name, 'passed', flush=True)
    seed.require(identity(root) == info, 'Build or lab identity changed')
    report['seconds'] = round(time.monotonic() - start, 2)
    temp = folder / 'summary.tmp'
    temp.write_text(json.dumps(report, indent=2) + '\n')
    temp.rename(folder / 'summary.json')
    print('Verified summary SHA-256:', sha(folder / 'summary.json'))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', required=True, type=Path)
    parser.add_argument('--fork', type=int, choices=(6, 7), default=7)
    parser.add_argument('--windows', type=int, choices=range(1, 11), default=1)
    parser.add_argument('--prepare-hours', type=seed.prepare_hours, metavar=f'1..{seed.MAX_PREPARE_HOURS}')
    args = parser.parse_args()
    if args.prepare_hours and args.fork != 7:
        parser.error('Only HF7 requires a private chain prefix')
    seed.require(sys.platform == 'linux' and os.geteuid() != 0, 'Use an ordinary Linux lab account')
    os.umask(0o077)
    with (OUT / 'qualification.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        run(args.root.resolve(strict=True), args.fork, args.windows, args.prepare_hours)
