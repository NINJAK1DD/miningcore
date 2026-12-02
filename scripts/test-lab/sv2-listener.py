"""Exercise the actual Miningcore host, its Rust child and Bitcoin Core on loopback."""

import argparse
from contextlib import ExitStack, contextmanager
import json
import os
from pathlib import Path
import resource
import secrets
import shutil
import signal
import socket
import subprocess
import tempfile
import time


ROOT = Path(__file__).resolve().parents[2]
CORE = Path("/opt/miningcore-test-lab/bitcoin-31.1")


def wait_for(predicate, message, seconds=45):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.1)
    raise RuntimeError(message)


def stop(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=20)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
            raise RuntimeError("Lab process exceeded shutdown deadline")


def v1_probe(port):
    with socket.create_connection(("127.0.0.1", port), timeout=3) as sock:
        sock.sendall(b'{"id":1,"method":"mining.subscribe","params":[]}\n')
        with sock.makefile("rb") as stream:
            reply = json.loads(stream.readline(16384))
        assert reply["id"] == 1 and reply["result"] and not reply.get("error")


def refused(port):
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=1):
            return False
    except ConnectionRefusedError:
        return True


def helper_pids(pid, executable):
    result = set()
    for children in Path(f"/proc/{pid}/task").glob("*/children"):
        try:
            for child in children.read_text().split():
                # The worker deliberately disables dumps, which also restricts /proc/PID/exe.
                if Path(f"/proc/{child}/comm").read_text().strip() == executable.name[:15]:
                    result.add(int(child))
        except FileNotFoundError:
            continue
    return result


@contextmanager
def database():
    fields = dict(part.split("=", 1) for part in os.environ["MININGCORE_TEST_POSTGRES"].split(";") if part)
    if fields["Host"] != "127.0.0.1" or fields["Database"] != "miningcore_tests":
        raise ValueError("Use the disposable with-postgres.sh lab")
    name = "sv2_listener_" + secrets.token_hex(8)
    env = dict(os.environ, PGHOST=fields["Host"], PGPORT=fields["Port"],
               PGUSER=fields["Username"], PGPASSWORD=fields["Password"])
    subprocess.run(["createdb", name], env=env, check=True)
    try:
        subprocess.run(["psql", "-Xq", "-v", "ON_ERROR_STOP=1", "-d", name, "-f",
                        ROOT / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql"],
                       env=env, check=True, stdout=subprocess.DEVNULL)
        yield dict(host=fields["Host"], port=int(fields["Port"]), user=fields["Username"],
                   password=fields["Password"], database=name)
    finally:
        subprocess.run(["dropdb", name], env=env, check=True)


def run(work, app, tools, pg, sri_device=None):
    # Each file lives in a private temporary directory. The deployed helper path is
    # relative to the copied application, exactly as it is in normal pool startup.
    install = work / "app"
    shutil.copytree(app, install)
    helper = install / "miningcore-sv2-transport"
    helper.unlink(missing_ok=True)
    data = work / "bitcoin"
    data.mkdir()
    with ExitStack() as stack:
        ports = []
        for _ in range(5):
            sock = stack.enter_context(socket.socket())
            sock.bind(("127.0.0.1", 0))
            ports.append(sock.getsockname()[1])
        rpc, v1, v2, standalone, mining = ports
    with ExitStack() as stack:
        node = subprocess.Popen([CORE / "libexec/bitcoin-node", "-regtest", "-listen=0",
                                 "-connect=0", "-dnsseed=0", "-server", f"-datadir={data}",
                                 f"-rpcport={rpc}"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        stack.callback(stop, node)

        def cli(*args):
            return subprocess.check_output([CORE / "bin/bitcoin-cli", "-regtest", f"-datadir={data}",
                                            f"-rpcport={rpc}", *args], text=True, timeout=40).strip()

        if json.loads(cli("-rpcwait", "-rpcwaittimeout=30", "getblockchaininfo"))["chain"] != "regtest":
            raise RuntimeError("Expected Bitcoin Core regtest")
        cli("createwallet", "listener")
        payout = cli("getnewaddress", "", "legacy")
        cli("generatetoaddress", "101", payout)
        user, password = (data / "regtest/.cookie").read_text().strip().split(":", 1)
        pool = dict(id="btc", coin="bitcoin", enabled=True, enableInternalStratum=True, address=payout,
                    allowPeerlessRegtest=True, ports={v1: dict(listenAddress="127.0.0.1", difficulty=1)},
                    daemons=[dict(host="127.0.0.1", port=rpc, user=user, password=password)],
                    paymentProcessing=dict(enabled=False, payoutScheme="PPLNS"),
                    blockRefreshInterval=100, jobRebroadcastTimeout=30)
        config = dict(logging=dict(level="info", enableConsoleLog=True, enableConsoleColors=False),
                      api=dict(enabled=False), paymentProcessing=dict(enabled=False),
                      persistence=dict(postgres=pg), pools=[pool])
        config_file = work / "config.json"

        @contextmanager
        def host(case):
            config_file.write_text(json.dumps(config))
            log = work / (case + ".log")
            with log.open("wb") as output:
                proc = subprocess.Popen(["dotnet", install / "Miningcore.dll", "-c", config_file],
                                        cwd=install, stdout=output, stderr=subprocess.STDOUT)
                try:
                    yield proc, log
                finally:
                    stop(proc)

        def online(proc, log):
            def ready():
                if proc.poll() is not None:
                    raise RuntimeError(f"{log.stem} exited before readiness ({proc.returncode})")
                return "Pool Online" in log.read_text(errors="replace")
            # Exclusive sockets can spend part of the shared 90 s restart budget in TIME_WAIT.
            wait_for(ready, f"{log.stem} failed to become ready", seconds=110)

        with host("default") as (proc, log):
            online(proc, log)
            v1_probe(v1)
            assert refused(v2) and not helper_pids(proc.pid, helper)

        server = work / "server.key"
        cert = work / "server.cert"
        def generate(path):
            lines = subprocess.check_output([tools / "sv2-cert", "generate", path], text=True).splitlines()
            return dict(line.split(": ", 1) for line in lines)

        with tempfile.TemporaryDirectory(dir=work) as signer:
            authority = Path(signer) / "authority"
            pin = generate(authority)
            static = generate(server)
            now = int(time.time())
            subprocess.run([tools / "sv2-cert", "issue", authority, static["Public key"],
                            str(now - 60), str(now + 3600), cert], check=True)
        pool["experimentalSv2"] = dict(enabled=True, port=v2, serverKeyFile=str(server),
                                       certificateFile=str(cert), authorityPublicKey=pin["SV2 authority encoding"])
        shutil.copy2(tools / helper.name, helper)
        good = cert.read_bytes()
        cert.write_bytes(bytes(len(good)))
        with host("invalid") as (proc, log):
            proc.wait(timeout=45)
            diagnostics = log.read_text()
            assert "Experimental SV2 startup failed" in diagnostics and "Pool Online" not in diagnostics
            assert refused(v1) and refused(v2)
        cert.write_bytes(good)
        pool["experimentalSv2"]["port"] = v1
        with host("collision") as (proc, log):
            proc.wait(timeout=20)
            assert "Stratum listener conflict" in log.read_text() and refused(v1)
        pool["experimentalSv2"]["port"] = v2

        def probe(port):
            subprocess.run([tools / "sv2-wire-check", str(port), pin["Public key"], static["Public key"],
                            "--listener-only"], check=True, timeout=20)

        with host("enabled") as (proc, log):
            online(proc, log)
            probe(v2)
            v1_probe(v1)
            children = helper_pids(proc.pid, helper)
            assert len(children) == 1
            with socket.create_connection(("127.0.0.1", v2), timeout=3) as partial:
                partial.sendall(bytes(1))
                stop(proc)
                assert proc.returncode == 0
                assert partial.recv(1) == b""
            assert not Path(f"/proc/{children.pop()}").exists() and refused(v1) and refused(v2)

        with host("restart") as (proc, log):
            online(proc, log)
            probe(v2)
            children = helper_pids(proc.pid, helper)
            assert len(children) == 1
            os.kill(children.pop(), signal.SIGKILL)
            wait_for(lambda: refused(v2), "SV2 continued accepting after helper exit")
            v1_probe(v1)
        assert refused(v1) and refused(v2)

        pool["ports"] = {}
        pool["experimentalSv2"]["port"] = standalone
        with host("sv2-only") as (proc, log):
            online(proc, log)
            assert refused(v1)
            probe(standalone)
        assert refused(standalone)

        if sri_device:
            miner = cli("getnewaddress", "", "legacy")
            pool["experimentalSv2"].update(port=mining, standardChannels=True)
            with host("standard") as (proc, log):
                online(proc, log)
                subprocess.run([tools / "sv2-wire-check", str(mining), pin["Public key"], static["Public key"],
                                "--standard", miner, cli("getnewaddress", "", "legacy")], check=True, timeout=30)
                device_log = work / "sri.log"
                with device_log.open("wb") as output:
                    device = subprocess.Popen([sri_device, "--address-pool", f"127.0.0.1:{mining}",
                                               "--pubkey-pool", pin["SV2 authority encoding"],
                                               "--id-user", miner + ".sri", "--cores", "1"],
                                              env=dict(os.environ, RUST_LOG="info"), stdout=output,
                                              stderr=subprocess.STDOUT)
                    try:
                        def acknowledged():
                            if device.poll() is not None:
                                raise RuntimeError("SRI miner exited before acknowledgement")
                            return device_log.read_text(errors="replace").count("Received SubmitSharesSuccess") >= 2
                        wait_for(acknowledged, "SRI did not receive a share acknowledgement", seconds=90)
                    finally:
                        stop(device)
                # Only this device can advance height 101. Check the actual chain,
                # including payout ownership, separately from the pool database.
                assert int(cli("getblockcount")) >= 103
                block_hash = cli("getblockhash", "102")
                coinbase = json.loads(cli("getblock", block_hash, "2"))["tx"][0]
                assert any(v["value"] == 50 and v["scriptPubKey"].get("address") == payout
                           for v in coinbase["vout"])
                sql = """SELECT count(*) FROM shares s JOIN blocks b USING(poolid, blockheight)
                    WHERE s.poolid='btc' AND s.worker='sri' AND s.useragent='SV2'
                    AND s.miner=:'miner' AND b.miner=s.miner AND b.hash=:'hash'
                    AND s.sessionid IS NOT NULL AND s.difficulty>0
                    AND s.difficulty<=s.networkdifficulty AND s.actualdifficulty>=s.difficulty"""
                env = dict(os.environ, PGHOST=pg["host"], PGPORT=str(pg["port"]), PGUSER=pg["user"],
                           PGPASSWORD=pg["password"])
                def recorded():
                    result = subprocess.check_output(["psql", "-XAt", "-v", "ON_ERROR_STOP=1",
                                                      "-v", "miner=" + miner, "-v", "hash=" + block_hash,
                                                      "-d", pg["database"]], env=env, input=sql, text=True)
                    return result.strip() == "1"
                wait_for(recorded, "Missing or duplicate SRI share/block accounting")
                rejected_workers = subprocess.check_output(["psql", "-XAt", "-d", pg["database"], "-c",
                    "SELECT count(*) FROM shares WHERE worker IN ('first', 'second')"], env=env, text=True)
                assert rejected_workers.strip() == "0"
                print("Authenticated SRI standard-channel share admitted and recorded; Core block 102", block_hash)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="directory containing the built Miningcore.dll")
    parser.add_argument("tools", type=Path, help="directory containing the three locked SV2 lab binaries")
    parser.add_argument("--sri-device", type=Path, help="also mine and verify accounting with the upstream mining_device")
    args = parser.parse_args()
    os.umask(0o077)
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    with tempfile.TemporaryDirectory(prefix="miningcore-sv2-listener-") as workdir, database() as pg:
        run(Path(workdir), args.app.resolve(), args.tools.resolve(), pg,
            args.sri_device.resolve() if args.sri_device else None)
    print("Default, collision, credential rollback, V1/V2 coexistence, drain, restart and helper isolation passed")
