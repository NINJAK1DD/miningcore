#!/usr/bin/env python3
"""Exercise the private miner bridge without GPU access or a miner binary."""
import io
from pathlib import Path
import runpy
import signal
import socket
import subprocess
import sys
import unittest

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
        with self.assertRaises(ConnectionError):
            relay(self.client, child, self.parent, self.output)
        self.assertEqual(self.output.getvalue(), b'fourth proof')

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
