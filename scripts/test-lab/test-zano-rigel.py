#!/usr/bin/env python3
"""Exercise the private miner bridge without GPU access or a miner binary."""
import io
from pathlib import Path
import runpy
import selectors
import signal
import socket
import subprocess
import sys
import unittest
from concurrent.futures import ThreadPoolExecutor
from unittest.mock import patch

bridge = runpy.run_path(str(Path(__file__).with_name('zano-rigel.py')))
relay = bridge['relay']
stop_miner = bridge['stop_miner']


class MinerExitTests(unittest.TestCase):
    def setUp(self):
        self.client, self.miner_socket = socket.socketpair()
        self.parent, self.controller = socket.socketpair()
        for channel in (self.client, self.miner_socket, self.parent, self.controller):
            self.addCleanup(channel.close)
        self.output = io.BytesIO()

    def start(self, action='signal.SIG_DFL'):
        # Wait until the child installed its signal handler before closing stdin.
        script = (f'import signal,sys; signal.signal(signal.SIGTERM, {action}); '
                  'print("ready", flush=True); signal.pause()')
        child = subprocess.Popen([sys.executable, '-I', '-c', script], stdout=subprocess.PIPE)
        self.addCleanup(child.stdout.close)
        self.addCleanup(child.wait, timeout=5)
        self.addCleanup(child.kill)
        self.assertEqual(child.stdout.readline(), b'ready\n')
        return child

    def test_parent_stop(self):
        child = self.start()
        self.miner_socket.sendall(b'fourth proof')
        self.controller.close()
        relay(self.client, child, self.parent, self.output)
        self.assertEqual(self.output.getvalue(), b'fourth proof')
        stop_miner(child)
        self.assertEqual(child.returncode, -signal.SIGTERM)

    def test_unexpected_disconnect_after_data(self):
        child = self.start()
        self.miner_socket.sendall(b'fourth proof')
        self.miner_socket.close()
        with self.assertRaises(ConnectionError):
            relay(self.client, child, self.parent, self.output)
        self.assertEqual(self.output.getvalue(), b'fourth proof')

    def test_simultaneous_disconnect_and_stop(self):
        child = self.start()
        self.miner_socket.sendall(b'fourth proof')
        self.miner_socket.close()
        self.controller.close()
        # Return the parent's EOF first regardless of kernel readiness order.
        # The relay must still drain the last proof and notice the miner FIN.
        class ParentFirst(selectors.DefaultSelector):
            def select(selector, timeout=None):
                return sorted(super().select(timeout), key=lambda event: event[0].fileobj is self.client)

        with patch.object(selectors, 'DefaultSelector', ParentFirst), self.assertRaises(ConnectionError):
            relay(self.client, child, self.parent, self.output)
        self.assertEqual(self.output.getvalue(), b'fourth proof')

    def test_exit_between_relay_and_stop(self):
        child = self.start()
        self.controller.close()
        relay(self.client, child, self.parent, self.output)
        child.terminate()
        child.wait(timeout=5)
        with self.assertRaisesRegex(RuntimeError, 'before shutdown'):
            stop_miner(child)

    def send_traffic(self, size):
        child = self.start()
        self.miner_socket.settimeout(5)
        with ThreadPoolExecutor(max_workers=1) as executor:
            result = executor.submit(relay, self.client, child, self.parent, self.output)
            try:
                self.miner_socket.sendall(b'x' * size)
            finally:
                self.controller.close()
            result.result(timeout=5)

    def test_exact_traffic_limit(self):
        self.send_traffic(256 * 1024)
        self.assertEqual(self.output.getvalue(), b'x' * (256 * 1024))

    def test_traffic_over_limit(self):
        with self.assertRaisesRegex(RuntimeError, 'bounded Stratum session size'):
            self.send_traffic(256 * 1024 + 1)
        self.assertLessEqual(len(self.output.getvalue()), 256 * 1024)

    def test_unexpected_exit(self):
        child = self.start()
        child.terminate()
        child.wait(timeout=5)
        with self.assertRaisesRegex(RuntimeError, 'before shutdown'):
            relay(self.client, child, self.parent, self.output)

    def test_unsuccessful_exit_after_request(self):
        with self.assertRaisesRegex(RuntimeError, 'status 17'):
            stop_miner(self.start('lambda *_: sys.exit(17)'))

    def test_forced_termination(self):
        child = self.start('signal.SIG_IGN')
        with self.assertRaisesRegex(RuntimeError, 'Forced'):
            stop_miner(child, timeout=0.1)
        self.assertEqual(child.returncode, -signal.SIGKILL)


if __name__ == '__main__':
    unittest.main()
