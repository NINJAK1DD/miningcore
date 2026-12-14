"""Private Zano lab only. Bridge one sandboxed miner to the test's Stratum pipes."""
import hashlib
import os
import selectors
import socket
import subprocess
import sys


def main():
    # Check the mounted bytes, not a path that could have changed since validation.
    with open('/rigel', 'rb') as binary:
        if hashlib.file_digest(binary, 'sha256').hexdigest() != (
                '4d5c8a3fe7333235d6519becd7a3ffc40628a51ab70b84fec8edf38f7ef5d244'):
            raise RuntimeError('Expected the verified Rigel 1.23.2 Linux binary')
    if socket.if_nameindex() != [(1, 'lo')]:
        raise RuntimeError('Refusing to run outside a loopback-only network namespace')
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        listener.listen(1)
        listener.settimeout(15)
        # No pool URLs, wallet secrets, config files or clock settings from the host.
        miner = subprocess.Popen([
            '/rigel', '-a', 'progpowz', '-d', '0', '--temp-limit', 'tc[60-75]tm[85-98]',
            '--no-tui', '--no-watchdog',
            '-o', f'stratum+tcp://127.0.0.1:{listener.getsockname()[1]}',
            '-u', sys.argv[1], '-p', 'd=33554432', '-w', 'lab',
        ], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            client, _ = listener.accept()
            with client, selectors.DefaultSelector() as selector:
                selector.register(client, selectors.EVENT_READ)
                selector.register(sys.stdin, selectors.EVENT_READ)
                remaining = 256 * 1024
                while True:
                    for key, _ in selector.select():
                        data = os.read(key.fd, 4096)
                        if not data:
                            return
                        if key.fileobj is client:
                            remaining -= len(data)
                            if remaining < 0:
                                raise RuntimeError('Exceeded bounded Stratum session size')
                            sys.stdout.buffer.write(data)
                            sys.stdout.buffer.flush()
                        else:
                            client.sendall(data)
        finally:
            miner.terminate()
            try:
                miner.wait(timeout=3)
            except subprocess.TimeoutExpired:
                miner.kill()
                miner.wait()


if __name__ == '__main__':
    main()
