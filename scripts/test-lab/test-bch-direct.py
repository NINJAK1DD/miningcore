"""Exercise BCH direct SOLO over loopback SV1, using with-postgres.sh and pinned BCHN only."""
import argparse
import hashlib
import http.client
import http.server
import json
import os
from pathlib import Path
import secrets
import selectors
import signal
import socket
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from decimal import Decimal

ROOT = Path(__file__).resolve().parents[2]


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait(probe, process):
    for _ in range(120):
        if process.poll() is not None:
            raise RuntimeError("lab service exited during qualification")
        if result := probe():
            return result
        time.sleep(0.5)
    raise TimeoutError("qualification condition not reached")


@contextmanager
def service(work, args, label):
    with (work / label).open("ab") as log:
        proc = subprocess.Popen(args, cwd=work, stdout=log, stderr=subprocess.STDOUT)
        try:
            yield proc
        finally:
            if proc.poll() is None:
                proc.send_signal(signal.SIGINT)
                try:
                    proc.wait(25)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
                    raise


def digest(data):
    return hashlib.sha256(hashlib.sha256(data).digest()).digest()


def request(stream, number, method, params):
    stream.write(json.dumps(dict(id=number, method=method, params=params)).encode() + b"\n")
    while True:
        response = json.loads(stream.readline(65536))
        if response.get("id") == number:
            if response.get("error") or not response.get("result"):
                raise RuntimeError(f"{method} failed")
            return response["result"]


def authorized_job(sock, address):
    stream = sock.makefile("rwb", buffering=0)
    _, extra, length = request(stream, 1, "mining.subscribe", ["BCH-lab/1"])
    login = address + ".finder"
    request(stream, 2, "mining.authorize", [login, "x"])
    while True:
        notification = json.loads(stream.readline(65536))
        if notification.get("method") == "mining.notify":
            break
    return stream, login, extra, "00" * length, notification["params"]


@contextmanager
def lost_reply(node_port):
    # Hold the reply only AFTER BCHN has accepted the block. The test can
    # then kill its disposable pool while the durable row is still prepared.
    accepted = threading.Event()
    release = threading.Event()

    class Relay(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            body = self.rfile.read(int(self.headers["Content-Length"]))
            payload = json.loads(body)
            calls = payload if isinstance(payload, list) else [payload]
            upstream = http.client.HTTPConnection("127.0.0.1", node_port, timeout=15)
            try:
                upstream.request("POST", self.path, body, {
                    "Authorization": self.headers["Authorization"], "Content-Type": "application/json"})
                response = upstream.getresponse()
                result = response.read()
                # Ignore the startup capability probe (no block parameter).
                submitted = {call["id"] for call in calls if call["method"] == "submitblock" and call.get("params")}
                if submitted:
                    parsed = json.loads(result)
                    replies = parsed if isinstance(parsed, list) else [parsed]
                    if response.status == 200 and any(reply["id"] in submitted and reply.get("error") is None
                                                      and reply["result"] is None for reply in replies):
                        accepted.set()
                    release.wait(25)
                    return
                self.send_response(response.status)
                self.send_header("Content-Length", str(len(result)))
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(result)
            finally:
                upstream.close()

    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Relay) as relay:
        thread = threading.Thread(target=relay.serve_forever)
        thread.start()
        try:
            yield relay.server_port, accepted
        finally:
            release.set()
            relay.shutdown()
            thread.join()


def solve(sock, peer, address, rpc, fee, *, disconnect=False):
    stream, login, extra, extra2, work = authorized_job(sock, address)
    job, prev, left, right, branches, version, bits, stamp, _ = work
    other = rpc("getnewaddress", wallet="finder")
    second, user, prefix, suffix, sibling = authorized_job(peer, other)
    assert job != sibling[0] and prev == sibling[1]
    alternate = rpc("decoderawtransaction", sibling[2] + prefix + suffix + sibling[3])["vout"]
    assert alternate[0]["scriptPubKey"]["hex"] == rpc("validateaddress", other)["scriptPubKey"]
    # A connection must never be able to submit another worker's job.
    second.write(json.dumps(dict(id=3, method="mining.submit",
                                params=[user, job, suffix, stamp, "00000000"])).encode() + b"\n")
    while True:
        response = json.loads(second.readline(65536))
        if response.get("id") == 3:
            assert response["error"]["code"] == 21 and not response.get("result")
            break
    assert branches, "expected fee-bearing template"
    coinbase = left + extra + extra2 + right
    outputs = rpc("decoderawtransaction", coinbase)["vout"]
    assert len(outputs) == 2
    amounts = [o["value"] * 100_000_000 for o in outputs]
    assert sum(amounts) > 5_000_000_000 and amounts[1] == sum(amounts) // 50
    for output, target in zip(outputs, [address, fee]):
        assert output["scriptPubKey"]["hex"] == rpc("validateaddress", target)["scriptPubKey"]
    return submit(stream, login, extra2, work, coinbase, amounts, rpc, disconnect)


def submit(stream, login, extra2, work, coinbase, amounts, rpc, disconnect=False):
    job, prev, _, _, branches, version, bits, stamp, _ = work
    merkle = digest(bytes.fromhex(coinbase))
    for branch in branches:
        merkle = digest(merkle + bytes.fromhex(branch))
    parent = b"".join(bytes.fromhex(prev[i:i+8])[::-1] for i in range(0, 64, 8))
    assert parent[::-1].hex() == rpc("getbestblockhash")
    header = bytes.fromhex(version)[::-1] + parent + merkle + bytes.fromhex(stamp)[::-1] + bytes.fromhex(bits)[::-1]
    target = int(bits[2:], 16) << (8 * (int(bits[:2], 16) - 3))
    for nonce in range(1000):
        proof = digest(header + nonce.to_bytes(4, "little"))
        if int.from_bytes(proof, "little") <= target:
            params = [login, job, extra2, stamp, f"{nonce:08x}"]
            if disconnect:
                stream.write(json.dumps(dict(id=3, method="mining.submit", params=params)).encode() + b"\n")
                stream.close()
            else:
                request(stream, 3, "mining.submit", params)
            return proof[::-1].hex(), coinbase, amounts
    raise RuntimeError("no regtest solution")


def hardware(listener, miner, fee, rpc, sql):
    # Only loopback. A separately managed, short-lived, source-restricted
    # bridge can forward the isolated spare ASIC here. Never forward RPC.
    with socket.socket() as inlet:
        inlet.bind(("127.0.0.1", int(os.environ["BCH_LAB_HARDWARE_PORT"])))
        inlet.listen(1)
        inlet.settimeout(180)
        print(f"Hardware lab ready: {miner}.gamma", flush=True)
        for session in (1, 2):
            with inlet.accept()[0] as device, socket.create_connection(("127.0.0.1", listener), 10) as pool:
                relay_session(device, pool, miner, fee, rpc, sql, session)
        print("Hardware reconnect verified", flush=True)


def relay_session(device, pool, miner, fee, rpc, sql, session):
    jobs, proofs, pending = {}, {}, {device: b"", pool: b""}
    sub = extra = None
    deadline = time.monotonic() + 100
    with selectors.DefaultSelector() as selector:
        selector.register(device, selectors.EVENT_READ, pool)
        selector.register(pool, selectors.EVENT_READ, device)
        while time.monotonic() < deadline:
            for key, _ in selector.select(1):
                source = key.fileobj
                data = source.recv(8192)
                if not data:
                    raise RuntimeError("ASIC disconnected before acceptance")
                pending[source] += data
                assert len(pending[source]) < 65536
                while b"\n" in pending[source]:
                    line, pending[source] = pending[source].split(b"\n", 1)
                    msg = json.loads(line)
                    method, ident = msg.get("method"), msg.get("id")
                    params = msg.get("params")
                    if source is device:
                        if method == "mining.subscribe":
                            sub = ident
                        if method == "mining.authorize":
                            assert params[0] == miner + ".gamma"
                        if method == "mining.submit":
                            job = jobs[params[1]]
                            proofs[ident] = job[2] + extra + params[2] + job[3]
                    elif method == "mining.notify":
                        jobs[params[0]] = params
                    elif method == "mining.set_difficulty":
                        print(f"Hardware session {session} assigned difficulty {params[0]}", flush=True)
                    elif ident is not None and ident == sub:
                        extra = msg["result"][1]
                    elif ident in proofs and msg.get("result") is True:
                        key.data.sendall(line + b"\n")
                        raw = proofs[ident]
                        txid = digest(bytes.fromhex(raw))[::-1].hex()
                        block = sql("-c", "SELECT hash FROM blocks WHERE settlementmode='coinbase-direct' "
                                    f"AND transactionconfirmationdata='{txid}' AND miner='{miner}'")
                        assert len(block) == 64
                        actual = rpc("getblock", block, "2")["tx"][0]
                        assert actual["txid"] == txid and len(actual["vout"]) == 2
                        values = [o["value"] * 100_000_000 for o in actual["vout"]]
                        assert values[1] == sum(values) // 50 and values[0] > 0
                        for output, addr in zip(actual["vout"], (miner, fee)):
                            assert output["scriptPubKey"]["hex"] == rpc("validateaddress", addr)["scriptPubKey"]
                        print(f"Hardware session {session}: accepted {block} txid={txid} amounts={values}", flush=True)
                        return
                    key.data.sendall(line + b"\n")
    raise TimeoutError("no accepted hardware proof")


def run(work, scenario):
    cs = dict(p.split("=", 1) for p in os.environ["MININGCORE_TEST_POSTGRES"].split(";") if p)
    if cs["Host"] != "127.0.0.1" or cs["Database"] != "miningcore_tests" or not __debug__:
        raise RuntimeError("requires with-postgres.sh and enabled assertions")
    pg = Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"])
    db = "cash_" + secrets.token_hex(8)
    env = dict(os.environ, PGHOST=cs["Host"], PGPORT=cs["Port"], PGUSER=cs["Username"],
               PGPASSWORD=cs["Password"], PGDATABASE=cs["Database"])

    def sql(*args):
        return subprocess.check_output([pg / "psql", "-XAtq", "-v", "ON_ERROR_STOP=1", *args],
                                       env=env, text=True).strip()

    if not sql("-c", "SHOW data_directory").startswith("/tmp/miningcore-lab-postgres."):
        raise RuntimeError("not a disposable lab cluster")
    subprocess.run([pg / "createdb", db], env=env, check=True)
    env["PGDATABASE"] = db
    env["PGOPTIONS"] = "-c client_min_messages=warning"
    scripts = ROOT / "src/Miningcore/Persistence/Postgres/Scripts"
    password = secrets.token_hex(24)
    subprocess.run([pg / "psql", "-Xq", "-v", "ON_ERROR_STOP=1"], text=True, env=env, check=True,
                   input=f"CREATE ROLE {db} LOGIN PASSWORD '{password}'; GRANT CREATE ON SCHEMA public TO {db};")
    schema = (scripts / "createdb.sql").read_text()
    assert schema.startswith("SET ROLE miningcore;")
    subprocess.run([pg / "psql", "-Xq", "-1", "-v", "ON_ERROR_STOP=1"], text=True, env=env,
                   input=schema.replace("SET ROLE miningcore;", f"SET ROLE {db};", 1),
                   stdout=subprocess.DEVNULL, check=True)
    for _ in range(2):
        sql("-c", f"SET ROLE {db}", "-f", scripts / "add_bitcoin_direct_solo.sql")
    sql("-c", f"SET miningcore.wallet_control_app_role='{db}'", "-f", scripts / "add_wallet_payout_control.sql")
    node = Path(os.environ["MININGCORE_TEST_BCHN"]).resolve()
    app = ROOT / "src/Miningcore/bin/Debug/net10.0/Miningcore.dll"
    rpc_port, listener = port(), port()
    args = ["-regtest", f"-datadir={work}", f"-rpcport={rpc_port}"]
    with service(work, [node, *args, "-connect=0", "-listen=0", "-dnsseed=0",
                        "-allowunconnectedmining", "-rpcbind=127.0.0.1"], "node.log") as daemon:
        def rpc(*params, wallet=None):
            path = [f"-rpcwallet={wallet}"] if wallet else []
            value = subprocess.check_output([node.with_name("bitcoin-cli"), *args, *path, "-rpcwait", *params],
                                            timeout=20, text=True).strip()
            return json.loads(value, parse_float=Decimal) if value.startswith(("{", "[")) else value

        for name in ("pool", "finder", "fee"):
            rpc("createwallet", name)
        pool, miner, fee = [rpc("getnewaddress", wallet=name) for name in ("pool", "finder", "fee")]
        rpc("generatetoaddress", "110", pool)
        rpc("sendtoaddress", pool, "1", wallet="pool")
        user, rpc_password = (work / "regtest/.cookie").read_text().strip().split(":", 1)
        cfg = {
            "api": {"enabled": False},
            "clusterName": "cash-lab", "logging": {"level": "info", "enableConsoleLog": True},
            "persistence": {"postgres": {"host": cs["Host"], "port": int(cs["Port"]), "database": db,
                                         "user": db, "password": password}},
            "paymentProcessing": {"enabled": True, "interval": 5},
            "shareRecoveryFile": str(work / "shares.txt"),
            "pools": [{"enabled": True, "coin": "bitcoin-cash", "addressType": "BCash", "address": pool,
                       "id": "cash", "soloCoinbasePayout": True, "enableInternalStratum": True,
                       "blockRefreshInterval": 1000, "jobRebroadcastTimeout": 10, "allowPeerlessRegtest": True,
                       "rewardRecipients": [{"address": fee, "percentage": 2}],
                       "ports": {listener: {"listenAddress": "127.0.0.1", "difficulty": 1}},
                       "daemons": [{"host": "127.0.0.1", "port": rpc_port, "user": user, "password": rpc_password,
                                    "httpPath": "/wallet/pool"}],
                       "paymentProcessing": {"enabled": True, "minimumPayment": 0.01, "payoutScheme": "SOLO"}}]
        }
        if os.environ.get("BCH_LAB_HARDWARE_PORT"):
            cfg["pools"][0]["ports"][listener]["difficulty"] = 1024
        config = work / "config.json"
        config.write_text(json.dumps(cfg))

        def connect():
            try:
                return socket.create_connection(("127.0.0.1", listener), timeout=15)
            except ConnectionRefusedError:
                return None

        def database():
            return sql("-c", "SELECT status,settlementmode,miner,hash,directminerrewardsatoshis FROM blocks")

        command = ["dotnet", app, "-c", config]
        def restart(direct, endpoint):
            nonlocal listener
            settings = cfg["pools"][0]
            options = settings["ports"][listener]
            listener = port()
            settings["ports"] = {listener: options}
            settings["soloCoinbasePayout"] = direct
            settings["daemons"][0]["port"] = endpoint
            config.write_text(json.dumps(cfg))
            return service(work, command, "pool.log")

        def recover_owner(dead):
            # Disposable, paused cluster only. Verify this exact owner is gone
            # and no wallet batch exists. Exercise the audited release path,
            # never delete the durable marker or bypass its advisory lock.
            assert dead.returncode == -signal.SIGKILL
            assert sql("-c", "SELECT owner_process_id FROM payout_manager_ownership") == str(dead.pid)
            assert sql("-c", "SELECT count(*) FROM payment_batches") == "0"
            recovery = db + "_recovery"
            secret = secrets.token_hex(24)
            sql("-c", f"CREATE ROLE {recovery} LOGIN NOINHERIT PASSWORD '{secret}'")
            guide = (ROOT / "docs/database.md").read_text()
            section = guide.split("<!-- BEGIN DEDICATED RECOVERY GRANTS -->")[1]
            grants = section.split("```sql\n")[1].split("```")[0].replace("miningcore_recovery", recovery)
            grants = grants.replace("DATABASE miningcore ", f"DATABASE {db} ").replace("PUBLIC, miningcore;", f"PUBLIC, {db};")
            subprocess.run([pg / "psql", "-Xq", "-1", "-v", "ON_ERROR_STOP=1", "-v", "expected_database=" + db,
                            "-v", "operator_sql_dir=" + str(ROOT / "scripts/ops"), "-f", "-"], input=grants,
                           text=True, env=env, stdout=subprocess.DEVNULL, check=True, timeout=20)
            sql("-c", f"GRANT USAGE ON SCHEMA miningcore_payout_control TO {recovery}; "
                f"GRANT SELECT ON miningcore_payout_control.state, miningcore_payout_control.batches TO {recovery}")
            owner_config = work / "recovery.json"
            settings = dict(cfg["persistence"]["postgres"], user=recovery, password=secret)
            owner_config.write_text(json.dumps({"persistence": {"postgres": settings}, "pools": []}))
            probe = ROOT / "src/Miningcore.Tests.ProcessHost/bin/Debug/net10.0/Miningcore.Tests.ProcessHost.dll"
            subprocess.run(["dotnet", probe, "payout-release-probe", owner_config], cwd=work, check=True,
                           timeout=30, stdout=subprocess.DEVNULL)
            assert sql("-c", "SELECT owner_id IS NULL FROM payout_manager_ownership") == "t"

        if scenario == "prefix":
            short = miner.split(":", 1)[1]
            with restart(False, rpc_port) as server:
                with wait(connect, server) as client:
                    connection, _, _, _, _ = authorized_job(client, short)
                    connection.close()
            with restart(True, rpc_port) as server:
                with wait(connect, server) as client, client.makefile("rwb", buffering=0) as connection:
                    request(connection, 1, "mining.subscribe", ["BCH-lab/1"])
                    connection.write(json.dumps(dict(id=2, method="mining.authorize",
                                                      params=[short + ".finder", "x"])).encode() + b"\n")
                    while True:
                        line = connection.readline(65536)
                        if not line:
                            break
                        reply = json.loads(line)
                        assert reply.get("method") != "mining.notify"
                        if reply.get("id") == 2:
                            assert not reply.get("result") and reply["error"]["code"] == 24
                            break
                with connect() as client:
                    connection, _, _, _, _ = authorized_job(client, miner)
                    connection.close()
                assert database() == ""
                print("Prefixless accepted for custodial only; full CashAddr accepted for direct; no blocks")
            return

        if scenario == "cutover":
            old = rpc("getnewaddress", wallet="finder")

            def state():
                return sql("-c", "SELECT status,coalesce(settlementmode,'ordinary') FROM blocks ORDER BY blockheight")

            def ledger():
                return (Decimal(sql("-c", "SELECT coalesce(sum(amount),0) FROM balances")),
                        sql("-c", "SELECT count(*) FROM payments"), sql("-c", "SELECT count(*) FROM payment_batches"))

            with restart(False, rpc_port) as server:
                with wait(connect, server) as sock:
                    stream, login, extra, extra2, work_job = authorized_job(sock, old)
                    assert work_job[4], "expected fee-bearing custodial template"
                    coinbase = work_job[2] + extra + extra2 + work_job[3]
                    output, = rpc("decoderawtransaction", coinbase)["vout"]
                    assert output["scriptPubKey"]["hex"] == rpc("validateaddress", pool)["scriptPubKey"]
                    award = output["value"]
                    submit(stream, login, extra2, work_job, coinbase, [award], rpc)
                    stream.close()
                wait(lambda: state() == "pending|ordinary", server)

            rpc("sendtoaddress", pool, "1", wallet="pool")
            with restart(True, rpc_port) as server:
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee)
                wait(lambda: state() == "pending|ordinary\npending|coinbase-direct", server)
                rpc("generatetoaddress", "101", pool)
                wait(lambda: state() == "confirmed|ordinary\nconfirmed|coinbase-direct", server)
                assert ledger() == (award, "0", "0")
                assert sql("-c", f"SELECT count(*) FROM balances WHERE address='{miner}'") == "0"

            # Only the disposable cluster, after confirming the historical
            # liability and both immutable modes. No real wallets or funds.
            assert sql("-c", "SELECT miningcore_payout_control.set_paused(false,1,'disposable BCH regtest only')") == "2"
            with restart(True, rpc_port) as server:
                wait(lambda: ledger()[1] == "1", server)
                residual, count, batches = ledger()
                assert count == batches == "1" and 0 <= residual < Decimal("0.0002")
                txid = sql("-c", f"SELECT transactionconfirmationdata FROM payments WHERE address='{old}'")
                sent_tx = rpc("gettransaction", txid, wallet="pool")
                outputs = rpc("decoderawtransaction", sent_tx["hex"])["vout"]
                sent = Decimal(0)
                for address in (old, fee, miner):
                    script = rpc("validateaddress", address)["scriptPubKey"]
                    matches = [o["value"] for o in outputs if o["scriptPubKey"]["hex"] == script]
                    if address == miner:
                        assert not matches
                    else:
                        assert len(matches) == 1
                        sent += matches[0]
                assert sent + residual == award
                rpc("generatetoaddress", "1", pool)

            with restart(False, rpc_port) as server:
                with wait(connect, server):
                    pass
                time.sleep(11)  # two payout intervals
                assert server.poll() is None and ledger() == (residual, "1", "1")
                assert state() == "confirmed|ordinary\nconfirmed|coinbase-direct"
                print(f"Cutover and rollback: historical txid={txid} sent={sent} residual={residual} direct payments=0")
            return

        if scenario == "lost-reply":
            with lost_reply(rpc_port) as (proxy, accepted), restart(True, proxy) as server:
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee, disconnect=True)
                    assert accepted.wait(15), "no submitblock at the relay"
                txid = digest(bytes.fromhex(tx))[::-1].hex()
                assert rpc("getblock", block, "2")["tx"][0]["txid"] == txid
                raw = rpc("getblock", block, "0")
                assert sql("-c", "SELECT directsubmissionstate,directsubmissionblock FROM blocks") == "prepared|" + raw
                server.kill()
                server.wait(10)
            recover_owner(server)
            with restart(True, rpc_port) as server:
                with wait(connect, server):
                    pass
                wait(lambda: sql("-c", "SELECT directsubmissionstate FROM blocks") == "observed-active", server)
                assert sql("-c", "SELECT directsubmissionblock FROM blocks") == raw
                print(f"Recovered lost reply after process death: {block} txid={txid}")
        else:
            with service(work, command, "pool.log") as server:
                if os.environ.get("BCH_LAB_HARDWARE_PORT"):
                    with wait(connect, server):
                        pass
                    return hardware(listener, miner, fee, rpc, sql)
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee)
                assert rpc("getblock", block, "2")["tx"][0]["txid"] == digest(bytes.fromhex(tx))[::-1].hex()
        expected = f"|coinbase-direct|{miner}|{block}|{int(amounts[0])}"
        assert database() == "pending" + expected

        # A compatible rollback changes only future jobs.
        rpc("generatetoaddress", "101", pool)
        with restart(False, rpc_port) as server:
            wait(lambda: database() == "confirmed" + expected, server)
            assert sql("-c", "SELECT (SELECT count(*) FROM balances)+(SELECT count(*) FROM payments)") == "0"
            for name, amount in zip(("finder", "fee"), amounts):
                assert Decimal(rpc("getbalance", wallet=name)) * 100_000_000 == amount
            print(f"BCHN accepted {block} txid={digest(bytes.fromhex(tx))[::-1].hex()} "
                  f"finder={int(amounts[0])} fee={int(amounts[1])} balances=0 payments=0")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--scenario", choices=("normal", "prefix", "lost-reply", "cutover"), default="normal")
    options = parser.parse_args()
    if options.scenario != "normal" and os.environ.get("BCH_LAB_HARDWARE_PORT"):
        parser.error("software scenarios require BCH_LAB_HARDWARE_PORT unset")
    with tempfile.TemporaryDirectory(prefix="bch-direct-") as directory:
        run(Path(directory), options.scenario)
