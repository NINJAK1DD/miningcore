#!/usr/bin/env python3
"""Build a private TESTNET prefix by submitting real blocks to the pinned daemon."""
import argparse
import fcntl
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import time

REVISION = '09c052615e8327aca7d8c849f80d97f3342cc3d4'
GENESIS = '610f3b7d7bd87df12c4c56d7a48c111aa389700a49979d246c6366bf0243e5ed'
HF7 = 500001
LAB_TIP = HF7 + 80
MAX_PREPARE_HOURS = 96
# Offline all-PoW prefix and its private clones: sequence-factor scans reach genesis.
# This is a per-container entry limit, not a byte allocation.
SEED_L2_ENTRIES = 510_000


def memory_headroom(minimum=2048):
    available = re.search(r'^MemAvailable:\s+(\d+) kB$', Path('/proc/meminfo').read_text(), re.MULTILINE)
    require(available is not None, 'Cannot verify Linux memory headroom')
    mib = int(available[1]) // 1024
    require(mib >= minimum, f'Private TESTNET requires at least {minimum} MiB available memory')
    return mib


def cache_args(tip):
    if tip < HF7:
        return []
    # A cold 500k clone pulls the entire history into cache on its first
    # funding block. Allow room for that burst plus wallets and the test host.
    memory_headroom(8192)
    return ['--db-cache-l2', str(SEED_L2_ENTRIES)]


def prepare_hours(value):
    hours = int(value)
    if not 1 <= hours <= MAX_PREPARE_HOURS:
        raise argparse.ArgumentTypeError(f'Prefix generation requires 1–{MAX_PREPARE_HOURS} hours')
    return hours


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def binaries(root):
    source = root / 'zano-testnet-source'
    def git(*args):
        return subprocess.check_output(['git', *args], cwd=source)
    require(git('rev-parse', 'HEAD').decode().strip() == REVISION, 'Unexpected Zano revision')
    require(set(git('diff', '--name-only', 'HEAD').decode().splitlines()) <= {'CMakeLists.txt'} and
            (source / 'CMakeLists.txt').read_bytes() == git('show', 'HEAD:CMakeLists.txt').replace(
                b'-fuse-ld=gold', b'-fuse-ld=bfd'), 'Unexpected Zano source changes')
    build = source / 'build-testnet-gcc12'
    require('TESTNET:BOOL=ON' in (build / 'CMakeCache.txt').read_text().splitlines(), 'Require TESTNET build')
    result = {}
    for name in ('zanod', 'simplewallet'):
        with (build / 'src' / name).open('rb') as binary:
            result[name] = hashlib.file_digest(binary, 'sha256').hexdigest()
    return result


def header(rpc, height):
    reply = rpc('getblockheaderbyheight', {'height': height})
    block = reply['block_header']
    require(reply['status'] == 'OK' and block['height'] == height and not block.get('orphan_status')
            and re.fullmatch('[0-9a-f]{64}', block['hash']) and int(block['hash'], 16) != 0,
            'Noncanonical testnet header')
    return block


def verify_chain(rpc, tip):
    require(header(rpc, 0)['hash'] == GENESIS, 'Unexpected genesis')
    info = rpc('getinfo', {})
    # This upstream getinfo does not supply a network name; genesis is authoritative.
    require(info['height'] == tip + 1 and ('testnet' not in info or info['testnet'] is True),
            'Wrong TESTNET height or network')
    require(info.get('incoming_connections_count') == 0 and info.get('outgoing_connections_count') == 0,
            'Expected an isolated TESTNET daemon')
    if tip >= HF7 or tip == 1080:
        require(info.get('is_hardfok_active') == [True] * 7 + [tip >= HF7], 'Wrong TESTNET fork')
    return header(rpc, tip)['hash']


def varint(n):
    b = bytearray()
    while n >= 128:
        b.append((n & 127) | 128)
        n >>= 7
    b.append(n)
    return b


def mine(rpc, address, height, timestamp, extra='issue334-lab'):
    template = rpc('getblocktemplate', {'wallet_address': address, 'extra_text': extra, 'pos_block': False})
    require(template['height'] == height and int(template['difficulty']) == 1, f'Unexpected work at {height}')
    blob = bytearray.fromhex(template['blocktemplate_blob'])
    # TESTNET PoW header: version, nonce, previous hash, minor version, timestamp.
    offset = 41
    while blob[offset] & 128:
        offset += 1
    offset += 1
    end = offset
    while blob[end] & 128:
        end += 1
    blob[offset:end+1] = varint(timestamp)
    blob[1:9] = bytes(8)
    require(rpc('submitblock', [blob.hex()])['status'] == 'OK', f'Block not accepted at {height}')
    return blob.hex()


def private_seed(root):
    seed = root / 'zano-hf7-seed'
    seed.mkdir(mode=0o700, exist_ok=True)
    require(not seed.is_symlink() and seed.is_dir() and seed.stat().st_uid == os.getuid()
            and not seed.stat().st_mode & 0o077, 'Require private owned seed directory')
    return seed


def clone_seed(root, data):
    # Never point a rehearsal at the seed or share its inode, wallets or mempool.
    seed = private_seed(root)
    with (seed / 'lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_SH | fcntl.LOCK_NB)
        metadata = json.loads((seed / 'complete.json').read_text())
        require(metadata['binaries'] == binaries(root), 'Seed binary identity changed')
        source = seed / 'chain/blockchain_lmdb_v4/data.mdb'
        require(source.resolve(strict=True) == source and source.is_file(), 'Invalid TESTNET database')
        destination = data / 'blockchain_lmdb_v4'
        destination.mkdir(mode=0o700)
        shutil.copyfile(source, destination / 'data.mdb')
        return metadata['tip']


def port():
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]


def build(root, seed, hours):
    digests = binaries(root)
    bins = root / 'zano-testnet-source/build-testnet-gcc12/src'
    data = seed / 'chain'
    data.mkdir(mode=0o700, exist_ok=True)
    require(not data.is_symlink(), 'Refusing redirected chain directory')
    config = seed / 'config.json'
    if not config.exists():
        require(not any(data.iterdir()), 'Refuse to adopt existing chain')
        config.write_text(json.dumps({'base': int(time.time()) - HF7 * 120 - 86400, 'binaries': digests}))
    settings = json.loads(config.read_text())
    require(settings['binaries'] == digests, 'Seed binary identity changed')
    memory_headroom()
    dp = port()
    with (seed / 'bootstrap.log').open('a') as log:
        node = subprocess.Popen([bins / 'zanod', '--data-dir', data, '--log-dir', data, '--offline-mode',
            '--db-cache-l2', str(SEED_L2_ENTRIES),
            '--no-console', '--no-predownload', '--disable-upnp', '--disable-ntp', '--rpc-ignore-offline',
            '--rpc-bind-ip', '127.0.0.1', '--rpc-bind-port', str(dp), '--p2p-bind-ip', '127.0.0.1',
            '--p2p-bind-port', str(port())], cwd=seed, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        conn = http.client.HTTPConnection('127.0.0.1', dp, timeout=60)
        def rpc(method, params=None):
            require(node.poll() is None, 'Seed daemon exited')
            body = json.dumps(dict(jsonrpc='2.0', id='lab', method=method, params=params or {}))
            # Avoid the daemon's delayed ACK on successive loopback calls.
            conn.request('POST', '/json_rpc', body, {'Content-Type': 'application/json', 'Connection': 'close'})
            response = json.loads(conn.getresponse().read())
            require(not response.get('error'), f'{method} refused by private TESTNET daemon')
            return response['result']
        try:
            deadline = time.monotonic() + 180
            while True:
                try:
                    info = rpc('getinfo')
                    break
                except (OSError, RuntimeError):
                    conn.close()
                    require(time.monotonic() < deadline and node.poll() is None, 'Seed startup failed')
                    time.sleep(.25)
            first = info['height']
            require(1 <= first <= HF7 + 1, 'Unexpected bootstrap height')
            previous = verify_chain(rpc, first - 1)
            address_file = seed / 'destination'
            if not address_file.exists():
                wp = port()
                wallet = seed / 'burn.wallet'
                args = [bins / 'simplewallet', '--password', 'Disposable-334-seed-only',
                        '--daemon-address', f'http://127.0.0.1:{dp}', '--log-file', seed / 'wallet.log',
                        '--no-white-list', '--disable-tor-relay']
                if not wallet.exists():
                    subprocess.run(args + ['--generate-new-wallet', wallet, 'address'], cwd=seed, stdout=log,
                                   stderr=subprocess.STDOUT, timeout=30)
                require(wallet.is_file(), 'Disposable seed wallet missing')
                child = subprocess.Popen(args + ['--wallet-file', wallet, '--rpc-bind-ip', '127.0.0.1',
                    '--rpc-bind-port', str(wp), '--unsecure-no-auth'], cwd=seed, stdin=subprocess.DEVNULL,
                    stdout=log, stderr=subprocess.STDOUT)
                try:
                    client = http.client.HTTPConnection('127.0.0.1', wp, timeout=10)
                    for _ in range(120):
                        try:
                            client.request('POST', '/json_rpc', '{"jsonrpc":"2.0","id":"lab","method":"getaddress"}',
                                           {'Content-Type': 'application/json'})
                            address_file.write_text(json.loads(client.getresponse().read())['result']['address'])
                            break
                        except OSError:
                            client.close()
                            require(child.poll() is None, 'Seed wallet exited')
                            time.sleep(.25)
                finally:
                    client.close()
                    child.terminate()
                    child.wait(timeout=30)
            address = address_file.read_text()
            start = time.monotonic()
            print(f'Verified TESTNET prefix, starting height {first}, previous={previous}, '
                  f'L2={SEED_L2_ENTRIES}', flush=True)
            for height in range(first, HF7 + 1):
                if (seed / 'STOP').exists() or time.monotonic() - start > hours * 3600:
                    raise TimeoutError('Paused; resume from the private seed directory')
                if height == first or height % 100 == 0:
                    available = memory_headroom()
                if height % 1000 == 1:
                    require(shutil.disk_usage(seed).free > 20 * 1024**3, 'Low disk space')
                mine(rpc, address, height, settings['base'] + height * 120)
                if height % 5000 == 0 or height in (1, 100, 1051, 2000, HF7):
                    verify_chain(rpc, height)
                    rate = (height - first + 1) / (time.monotonic() - start)
                    print(f'Canonical TESTNET height {height}, {rate:.2f} blocks/s, '
                          f'{available} MiB available', flush=True)
            tip_hash = verify_chain(rpc, HF7)
        finally:
            conn.close()
            node.terminate()
            try:
                node.wait(timeout=120)
            except subprocess.TimeoutExpired:
                node.kill()
                node.wait()
                raise
        require(node.returncode == 0, 'Unclean daemon shutdown')
        require(binaries(root) == digests, 'Lab executables changed during prefix generation')
        marker = seed / 'complete.tmp'
        marker.write_text(json.dumps({'tip': tip_hash, 'binaries': digests}))
        marker.rename(seed / 'complete.json')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--hours', type=prepare_hours, default=8, metavar=f'1..{MAX_PREPARE_HOURS}')
    options = parser.parse_args()
    require(os.geteuid() != 0, 'Run as an ordinary lab user')
    os.umask(0o077)
    root = options.root.resolve(strict=True)
    seed = private_seed(root)
    with (seed / 'lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        require(not (seed / 'complete.json').exists(), 'Completed seed already present')
        build(root, seed, options.hours)
