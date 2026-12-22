"""Private Zano lab only. Bridge one sandboxed miner to the test's Stratum pipes."""
import hashlib
import os
import selectors
import signal
import socket
import subprocess
import sys


def relay(client, miner, parent, output):
    remaining = 256 * 1024
    with selectors.DefaultSelector() as selector:
        selector.register(client, selectors.EVENT_READ)
        selector.register(parent, selectors.EVENT_READ)
        while True:
            if miner.poll() is not None:
                raise RuntimeError(f'Miner exited before shutdown (status {miner.returncode})')
            # Give a simultaneous miner EOF priority over a parent stop request.
            for key, _ in sorted(selector.select(1), key=lambda event: event[0].fileobj is parent):
                data = os.read(key.fd, 4096)
                if key.fileobj is client:
                    if not data:
                        raise ConnectionError('Miner disconnected before shutdown')
                    remaining -= len(data)
                    if remaining < 0:
                        raise RuntimeError('Exceeded bounded Stratum session size')
                    output.write(data)
                    output.flush()
                    # Check for a queued FIN after the last data packet before
                    # accepting simultaneous EOF on the parent pipe.
                    break
                elif not data:
                    return
                else:
                    client.sendall(data)


def stop_miner(miner, timeout=3):
    if miner.poll() is not None:
        raise RuntimeError(f'Miner exited before shutdown (status {miner.returncode})')
    miner.terminate()
    try:
        status = miner.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        miner.kill()
        miner.wait(timeout=timeout)
        raise RuntimeError('Forced miner shutdown') from None
    if status not in (0, -signal.SIGTERM):
        raise RuntimeError(f'Miner failed during shutdown (status {status})')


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
            with client:
                relay(client, miner, sys.stdin, sys.stdout.buffer)
                # Keep the socket open until we have requested termination.
                stop_miner(miner)
        except BaseException:
            if miner.poll() is None:
                try:
                    stop_miner(miner)
                except (OSError, RuntimeError, subprocess.TimeoutExpired):
                    pass  # Preserve the original bridge failure.
            raise


if __name__ == '__main__':
    main()
