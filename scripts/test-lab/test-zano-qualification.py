#!/usr/bin/env python3
"""Exercise qualification gates without a GPU, daemon, wallet or database."""
import argparse
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

spec = importlib.util.spec_from_file_location('qualify', Path(__file__).with_name('qualify-zano.py'))
qualify = importlib.util.module_from_spec(spec)
spec.loader.exec_module(qualify)
seed = qualify.seed


class TestQualification(unittest.TestCase):
    def test_only_hf7_clones_need_history_cache(self):
        with patch.object(Path, 'read_text', return_value='MemAvailable: 8388607 kB'):
            for tip in (30, 850, 1050, 1080):
                self.assertEqual([], seed.cache_args(tip))
            with self.assertRaises(RuntimeError):
                seed.cache_args(seed.LAB_TIP)
        with patch.object(Path, 'read_text', return_value='MemAvailable: 8388608 kB'):
            self.assertEqual(['--db-cache-l2', str(seed.SEED_L2_ENTRIES)], seed.cache_args(seed.LAB_TIP))
            self.assertGreater(seed.SEED_L2_ENTRIES, seed.LAB_TIP + 68)

    def test_seed_cache_headroom(self):
        self.assertGreater(seed.SEED_L2_ENTRIES, seed.HF7)
        with patch.object(Path, 'read_text', return_value='MemAvailable:    2097152 kB\n'):
            self.assertEqual(2048, seed.memory_headroom())
        for data in ('MemFree: 4194304 kB', 'MemAvailable: 2097151 kB', 'MemAvailable: unknown'):
            with patch.object(Path, 'read_text', return_value=data), self.assertRaises(RuntimeError):
                seed.memory_headroom()

    def test_prefix_budget(self):
        for hours in (1, 8, 24, 48, 96):
            self.assertEqual(hours, seed.prepare_hours(str(hours)))
        for hours in ('-1', '0', '97'):
            with self.assertRaises(argparse.ArgumentTypeError):
                seed.prepare_hours(hours)

    def test_isolated_chain(self):
        def rpc(method, params):
            if method == 'getinfo':
                return info
            return {'status': 'OK', 'block_header': dict(params, hash=seed.GENESIS if not params['height'] else 'a' * 64)}

        info = dict(height=seed.HF7 + 1, incoming_connections_count=0, outgoing_connections_count=0,
                    is_hardfok_active=[True] * 8)
        self.assertEqual('a' * 64, seed.verify_chain(rpc, seed.HF7))
        for key, bad in [('height', seed.HF7), ('is_hardfok_active', [True] * 7 + [False]),
                         ('testnet', False), ('incoming_connections_count', 1), ('outgoing_connections_count', 1)]:
            with patch.dict(info, {key: bad}), self.assertRaises(RuntimeError):
                seed.verify_chain(rpc, seed.HF7)

    def test_cold_copy_only(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(seed, 'binaries', return_value={'node': 'pinned'}):
            root = Path(tmp)
            data = root / 'fresh'
            data.mkdir()
            store = seed.private_seed(root)
            chain = store / 'chain/blockchain_lmdb_v4'
            chain.mkdir(parents=True)
            (chain / 'data.mdb').write_bytes(b'prefix')
            (chain / 'lock.mdb').touch()
            with self.assertRaises(FileNotFoundError):
                seed.clone_seed(root, data)
            for identity in ['changed', 'pinned']:
                (store / 'complete.json').write_text(json.dumps({'binaries': {'node': identity}, 'tip': 'a' * 64}))
                if identity == 'changed':
                    with self.assertRaises(RuntimeError):
                        seed.clone_seed(root, data)
            with (store / 'lock').open('a') as lock:
                seed.fcntl.flock(lock, seed.fcntl.LOCK_EX)
                with self.assertRaises(BlockingIOError):
                    seed.clone_seed(root, data)
            self.assertEqual('a' * 64, seed.clone_seed(root, data))
            clone = data / 'blockchain_lmdb_v4'
            self.assertEqual([clone / 'data.mdb'], list(clone.iterdir()))
            (clone / 'data.mdb').write_bytes(b'changed')
            self.assertEqual(b'prefix', (chain / 'data.mdb').read_bytes())

    def test_wallet_evidence(self):
        root = ET.fromstring('<TestRun><ResultSummary outcome="Completed"><Counters total="3" passed="3" '
                             'executed="3" failed="0"/></ResultSummary><Results/><TestDefinitions/></TestRun>')
        for i in range(3):
            identity = str(i)
            method = qualify.WALLET if i else qualify.CPU
            case = 'Payments.WalletPayoutControlIntegrationTests' if i else 'Mining.PoolFamilyAssignmentTests'
            definition = ET.SubElement(root.find('TestDefinitions'), 'UnitTest', id=identity)
            ET.SubElement(definition, 'Execution', id=identity)
            ET.SubElement(definition, 'TestMethod', name=method, className='Miningcore.Tests.' + case)
            name = method
            line = 'extended: CPU initial tip=500081, canonical V1/V2=2'
            if i:
                name += f'(coin: "zano", handlerType: typeof(Miningcore.Blockchain.Zano.ZanoPayoutHandler), cancel: {i == 1})'
                line = f'extended: receipts={1 if i == 1 else 31}, wallet matches=2, sends=2, outstanding=1, takeover refused'
            result = ET.SubElement(root.find('Results'), 'UnitTestResult', testId=identity,
                                   executionId=identity, outcome='Passed', testName=name)
            ET.SubElement(ET.SubElement(result, 'Output'), 'StdOut').text = line
        qualify.verify_wallet(root, seed.LAB_TIP)
        for before, after in [('500081', '1080'), ('sends=2', 'sends=3'), ('outstanding=1', 'outstanding=0'),
                              ('matches=2', 'matches=1'), ('receipts=31', 'receipts=1'), ('Passed', 'NotExecuted'),
                              ('executionId="2"', 'executionId="1"'), ('cancel: True', 'cancel: False'),
                              ('failed="0"', 'failed="1"')]:
            data = ET.tostring(root, encoding='unicode')
            self.assertIn(before, data)
            with self.assertRaises(RuntimeError):
                qualify.verify_wallet(ET.fromstring(data.replace(before, after, 1)), seed.LAB_TIP)


if __name__ == '__main__':
    unittest.main()
