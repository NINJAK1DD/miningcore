"""Exercise the pinned SRI reference topology against an isolated Bitcoin Core regtest."""

import argparse
from contextlib import ExitStack
from decimal import Decimal
import hashlib
import json
import os
from pathlib import Path
import resource
import shutil
import signal
import socket
import subprocess
import sys
import tarfile
import tempfile
import time

from cryptography.hazmat.primitives.asymmetric import ec


CORE = Path("/opt/miningcore-test-lab/bitcoin-31.1")
NODE = CORE / "libexec/bitcoin-node"
CLI = CORE / "bin/bitcoin-cli"
ARCHIVES = {
    "pool-apps-x86_64-unknown-linux-musl.tar.gz": (
        "f0398e919a5c72dc77c1681487c92498b136a07dee96b0cba76441ce278210ba",
        "./pool/pool_sv2",
    ),
    "miner-apps-x86_64-unknown-linux-musl.tar.gz": (
        "05afbee4c00149acc5b96dea0a59522cfebfbe1b26dec867f506375efb118ad9",
        "./translator/translator_sv2",
    ),
    "pooler-cpuminer-2.5.1-linux-x86_64.tar.gz": (
        "5fc7219fbb72dad32d64f11cd579383e53d8872f95309594fad2a07554a541f7",
        "minerd",
    ),
}


def verify(stream, expected):
    if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
        raise ValueError(f"SHA-256 mismatch for {stream.name}")


def prepare_binaries(assets, work):
    for path, digest in (
        (NODE, "92f78d0435fc078bd1c27fc056d8e6fe43c3b4f8231585cbc1e1cdcc5e3a0977"),
        (CLI, "4e3a0fde23ec768a61cdd193602be937b29b6e8f21bcb614af87a2786bf86034"),
    ):
        with path.open("rb") as stream:
            verify(stream, digest)
    for name, (digest, member) in ARCHIVES.items():
        with (assets / name).open("rb") as stream:
            verify(stream, digest)
            stream.seek(0)
            with tarfile.open(fileobj=stream, mode="r:gz") as archive:
                entry = archive.getmember(member)
                if not entry.isfile():
                    raise ValueError(f"Expected a regular file for {member}")
                target = work / Path(member).name
                with archive.extractfile(entry) as src, target.open("xb") as dst:
                    shutil.copyfileobj(src, dst)
                target.chmod(0o700)


def base58check(payload):
    checksum = hashlib.sha256(hashlib.sha256(payload).digest()).digest()[:4]
    data = payload + checksum
    leading = len(data) - len(data.lstrip(b"\x00"))
    value = int.from_bytes(data, "big")
    digits = []
    alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz"
    while value:
        value, digit = divmod(value, 58)
        digits.append(alphabet[digit])
    return "1" * leading + "".join(reversed(digits))


def authority_keypair():
    key = ec.generate_private_key(ec.SECP256K1()).private_numbers()
    return (
        base58check(b"\x01\x00" + key.public_numbers.x.to_bytes(32, "big")),
        base58check(key.private_value.to_bytes(32, "big")),
        key.public_numbers.x.to_bytes(32, "big").hex(),
    )


def reserve_port(stack):
    reservation = stack.enter_context(socket.socket())
    reservation.bind(("127.0.0.1", 0))
    return reservation, reservation.getsockname()[1]


def terminate(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def run(assets, probe, work, stack):
    prepare_binaries(assets, work)
    data = work / "node"
    data.mkdir(mode=0o700)
    rpc_socket, rpc_port = reserve_port(stack)
    pool_socket, pool_port = reserve_port(stack)
    proxy_socket, proxy_port = reserve_port(stack)
    # Ignore ambient POOL__/TRANSLATOR__ config, proxy variables and user dotfiles.
    env = {"HOME": str(work), "PATH": os.defpath, "LC_ALL": "C"}
    processes = []

    def start(program, *args):
        proc = subprocess.Popen(
            [program, *args], cwd=work, env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        stack.callback(terminate, proc)
        processes.append((program.name, proc))

    def rpc(*args):
        return subprocess.check_output(
            [CLI, "-regtest", f"-datadir={data}", f"-rpcport={rpc_port}", *args],
            env=env, text=True, timeout=35,
        ).strip()

    rpc_socket.close()
    start(NODE, "-regtest", "-listen=0", "-dnsseed=0", "-connect=0", "-server",
          "-ipcbind=unix", "-rpcbind=127.0.0.1", "-rpcallowip=127.0.0.1",
          f"-datadir={data}", f"-rpcport={rpc_port}")
    info = json.loads(rpc("-rpcwait", "-rpcwaittimeout=30", "getblockchaininfo"))
    if info["chain"] != "regtest" or info["blocks"] != 0:
        raise RuntimeError("Expected a fresh regtest chain")
    rpc("createwallet", "reference")
    payout = rpc("getnewaddress", "", "bech32")
    payout_script = json.loads(rpc("getaddressinfo", payout))["scriptPubKey"]
    # Mature the bootstrap coinbases and pass the single-opcode height range.
    rpc("generatetoaddress", "101", payout)

    public, secret, public_hex = authority_keypair()
    pool_conf = work / "pool.toml"
    pool_conf.write_text(f'''authority_public_key = "{public}"
authority_secret_key = "{secret}"
cert_validity_sec = 600
listen_address = "127.0.0.1:{pool_port}"
coinbase_reward_script = "addr({payout})"
pool_signature = "MiningcoreSV2Lab"
server_id = 1
shares_per_minute = 6.0
share_batch_size = 1
[template_provider_type.BitcoinCoreIpc]
version = 31
network = "regtest"
data_dir = "{data}"
fee_threshold = 100
min_interval = 1
''')
    proxy_conf = work / "translator.toml"
    proxy_conf.write_text(f'''downstream_address = "127.0.0.1"
downstream_port = {proxy_port}
max_supported_version = 2
min_supported_version = 2
downstream_extranonce2_size = 4
aggregate_channels = true
[downstream_difficulty_config]
min_individual_miner_hashrate = 10000.0
shares_per_minute = 60.0
enable_vardiff = false
job_keepalive_interval_secs = 5
[[upstreams]]
address = "127.0.0.1"
port = {pool_port}
authority_pubkey = "{public}"
user_identity = "reference"
''')
    pool_socket.close()
    start(work / "pool_sv2", "-c", pool_conf)
    _, _, other_hex = authority_keypair()
    subprocess.run([probe, str(pool_port), public_hex, other_hex], check=True, env=env, timeout=30)
    proxy_socket.close()
    start(work / "translator_sv2", "-c", proxy_conf)
    start(work / "minerd", "-a", "sha256d", "-t", "1", "-o",
          f"stratum+tcp://127.0.0.1:{proxy_port}", "-O", "reference:x", "--retry-pause=1")

    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        for name, proc in processes:
            if proc.poll() is not None:
                raise RuntimeError(f"{name} exited with status {proc.returncode}")
        if int(rpc("getblockcount")) >= 102:
            block = json.loads(rpc("getblock", rpc("getblockhash", "102"), "2"), parse_float=Decimal)
            coinbase = block["tx"][0]
            script = bytes.fromhex(coinbase["vin"][0]["coinbase"])
            paid = sum(out["value"] for out in coinbase["vout"]
                       if out["scriptPubKey"]["hex"] == payout_script)
            if b"MiningcoreSV2Lab" not in script or paid != Decimal("50"):
                raise RuntimeError("Unexpected coinbase tag or payout")
            print(f"SRI reference regtest passed: height 102, hash {block['hash']}, payout {paid} BTC")
            return
        time.sleep(0.25)
    raise RuntimeError("Timed out waiting for an external miner's regtest block")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assets", type=Path, help="directory with the three reference release archives")
    parser.add_argument("probe", type=Path, help="locked sv2-wire-check lab executable")
    args = parser.parse_args()
    if os.getuid() == 0:
        parser.error("run as the ordinary Ubuntu lab user")
    os.umask(0o077)
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    with tempfile.TemporaryDirectory(prefix="sv2-ref-", dir="/tmp") as tmp, ExitStack() as stack:
        run(args.assets.resolve(), args.probe.resolve(), Path(tmp), stack)
