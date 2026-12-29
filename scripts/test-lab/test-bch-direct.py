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
import shutil
import signal
import socket
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from decimal import Decimal, ROUND_DOWN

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


class WorkUnavailable(RuntimeError):
    pass


def request(stream, number, method, params):
    stream.write(json.dumps(dict(id=number, method=method, params=params)).encode() + b"\n")
    while True:
        response = json.loads(stream.readline(65536))
        if response.get("id") == number:
            if (response.get("error") or {}).get("message") == "work temporarily unavailable":
                raise WorkUnavailable(method)
            if response.get("error") or not response.get("result"):
                raise RuntimeError(f"{method} failed")
            return response["result"]


def authorized_job(sock, address, *, retry_unavailable=False):
    stream = sock.makefile("rwb", buffering=0)
    _, extra, length = request(stream, 1, "mining.subscribe", ["BCH-lab/1"])
    login = address + ".finder"
    for attempt in range(4):
        try:
            request(stream, 2, "mining.authorize", [login, "x"])
            break
        except WorkUnavailable:
            if not retry_unavailable or attempt == 3:
                raise
            time.sleep(1)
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


@contextmanager
def temporary_rpc_outage(node_port):
    # Keep submitblock connected while one identity or template RPC is
    # unavailable. An already issued proof must survive either outage.
    state = {"method": None, "submits": 0, "disabled": 0, "lookups": []}
    failed = threading.Event()

    class Relay(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            body = self.rfile.read(int(self.headers["Content-Length"]))
            payload = json.loads(body)
            calls = payload if isinstance(payload, list) else [payload]
            for call in calls:
                if call["method"] in ("getblock", "getrawtransaction"):
                    state["lookups"].append((call["method"], call.get("params")))
            blocks = [call["params"][0] for call in calls if call["method"] == "submitblock" and call.get("params")]
            if blocks:
                state["submits"] += len(blocks)
                if state["method"] == "header":
                    state["header"] = blocks[0][:160]
                    failed.set()
                    return
            if state["method"] == "*" or any(call["method"] == state["method"] for call in calls):
                result = [dict(id=call["id"], result=None,
                               error=dict(code=state.get("code", -28), message="lab daemon unavailable")) for call in calls]
                encoded = json.dumps(result if isinstance(payload, list) else result[0]).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(encoded)))
                self.end_headers()
                self.wfile.write(encoded)
                if state.get("code") == -100:
                    state["disabled"] += 1
                failed.set()
                return
            upstream = http.client.HTTPConnection("127.0.0.1", node_port, timeout=15)
            try:
                upstream.request("POST", self.path, body, {
                    "Authorization": self.headers["Authorization"],
                    "Content-Type": "application/json"})
                response = upstream.getresponse()
                data = response.read()
                self.send_response(response.status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            finally:
                upstream.close()

    relay = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Relay)
    thread = threading.Thread(target=relay.serve_forever, daemon=True)
    thread.start()
    try:
        yield relay.server_port, state, failed
    finally:
        relay.shutdown()
        thread.join()
        relay.server_close()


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


def restore_snapshot(work, pg, env, sql, rpc, wallets, block):
    # All Miningcore writers are stopped; BCHN remains online solely for wallet RPC.
    source = env["PGDATABASE"]
    target = source + "_restore"
    backup = work / "backup"
    backup.mkdir(mode=0o700)
    inventory = """
        SELECT (SELECT count(*) FROM blocks), (SELECT count(*) FROM balances),
               (SELECT count(*) FROM payments), (SELECT count(*) FROM payment_batches),
               (SELECT count(*) FROM miningcore_payout_control.batches),
               (SELECT count(*) FROM share_recovery_imports),
               (SELECT owner_id IS NULL FROM payout_manager_ownership),
               (SELECT paused FROM miningcore_payout_control.state)"""
    assert sql("-c", inventory) == "1|0|0|0|0|0|t|t"
    assert sql("-c", "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() "
               "AND pid<>pg_backend_pid() AND backend_type='client backend'") == "0"
    dump = backup / "ledger.dump"
    subprocess.run([pg / "pg_dump", "-Fc", "-f", dump], check=True, env=env, timeout=60)
    subprocess.run([pg / "createdb", target], check=True, env=env)
    subprocess.run([pg / "pg_restore", "-1", "-d", target, dump], env=env, check=True, timeout=60)
    assert sql("-d", target, "-c", inventory) == sql("-c", inventory)
    persisted = "SELECT row_to_json(b) FROM blocks b"
    assert sql("-d", target, "-c", persisted) == sql("-c", persisted)
    assert sql("-d", target, "-c", "SELECT status,settlementmode FROM blocks") == "pending|coinbase-direct"

    # A logical restore assigns new relation OIDs. Recreate the current audit
    # endpoint as the administrator; the historical one must not authorize release.
    scripts = ROOT / "src/Miningcore/Persistence/Postgres/Scripts"
    identity = "SELECT 'miningcore_audit_' || 'public.payout_manager_ownership'::regclass::oid::text"
    old = sql("-c", identity)
    current = sql("-d", target, "-c", identity)
    assert old != current
    for _ in range(2):
        sql("-d", target, "-c", f"SET ROLE {source}", "-f", scripts / "add_bitcoin_direct_solo.sql")
        sql("-d", target, "-f", scripts / "add_payout_recovery_audit.sql")
    for schema, allowed in ((old, "f"), (current, "t")):
        function = f"{schema}.record_payout_recovery(uuid,uuid,bigint,text,integer,timestamptz,timestamptz,text,integer,text)"
        assert sql("-d", target, "-c", f"SELECT has_function_privilege('{source}', '{function}', 'EXECUTE')") == allowed
    assert sql("-d", target, "-c", persisted) == sql("-c", persisted)
    assert sql("-d", target, "-c", inventory) == sql("-c", inventory)

    for name, address in wallets.items():
        saved = backup / f"{name}.dat"
        before = rpc("getwalletinfo", wallet=name)
        rpc("backupwallet", str(saved), wallet=name)
        rpc("unloadwallet", name)
        restored = work / "regtest/wallets" / f"restored-{name}"
        restored.mkdir()
        shutil.copyfile(saved, restored / "wallet.dat")
        rpc("loadwallet", restored.name)
        assert rpc("getaddressinfo", address, wallet=restored.name)["ismine"]
        after = rpc("getwalletinfo", wallet=restored.name)
        for key in ("balance", "unconfirmed_balance", "immature_balance", "txcount"):
            assert before[key] == after[key]
        if name != "pool":
            txid = rpc("getblock", block, "2")["tx"][0]["txid"]
            assert rpc("gettransaction", txid, wallet=restored.name)["blockhash"] == block
        rpc("unloadwallet", restored.name)
        rpc("loadwallet", name)

    # Restore the config and terminal witness at their original path; they are not portable.
    state = work / "state"
    files = [work / "config.json", work / "shares.txt", *(f for f in state.rglob("*") if f.is_file())]
    assert any(f.suffix == ".tail" for f in files)
    for path in files:
        archived = backup / path.relative_to(work)
        archived.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(path, archived)
        original = path.rename(path.with_suffix(path.suffix + ".original"))
        shutil.copyfile(archived, path)
        assert path.read_bytes() == original.read_bytes()
    return target


def race_import(work, command, pg, env, sql, target, block, raw):
    journal = work / "shares.txt"
    original = journal.read_bytes()
    config = work / "config.json"
    recover = [*command, "-rs", journal]

    def refused(reason):
        r = subprocess.run(recover, cwd=work, capture_output=True, timeout=30, text=True)
        assert r.returncode == 1 and reason in r.stdout + r.stderr, reason
        assert journal.read_bytes() == original

    settings = json.loads(config.read_text())
    # Offline-only mainnet test vector; never used for work or a wallet send.
    settings["pools"][0]["address"] = "bitcoincash:qpxz0c6fvest6g7ka6fnl7zzyakw0zq86cdndq7wlh"
    config.write_text(json.dumps(settings))
    refused("verify the original chain")
    settings = json.loads((work / "backup/config.json").read_text())
    settings["pools"][0]["coin"] = "bitcoin"
    config.write_text(json.dumps(settings))
    refused("verify the original chain")
    settings = json.loads((work / "backup/config.json").read_text())
    settings["persistence"]["postgres"]["database"] = target
    config.write_text(json.dumps(settings))
    refused("payout ledger")
    assert sql("-d", target, "-c", "SELECT count(*) FROM share_recovery_imports") == "0"
    assert sql("-d", target, "-c", "SELECT count(*) FROM blocks") == "1"
    shutil.copyfile(work / "backup/config.json", config)
    assert sql("-c", "SELECT count(*) FROM share_recovery_imports") == "0"

    # Recreate an inconsistent same-hash restore inside the import transaction.
    # A conflict must roll back both the synthetic row and the import manifest.
    sql("-c", """CREATE FUNCTION conflict_on_restore() RETURNS trigger LANGUAGE plpgsql AS
        $$ DECLARE damaged blocks%ROWTYPE;
        BEGIN
            IF pg_trigger_depth() = 1 THEN
                damaged := NEW;
                damaged.id := nextval(pg_get_serial_sequence('blocks', 'id'));
                damaged.directsubmissionblock := repeat('00', 81);
                INSERT INTO blocks SELECT damaged.*;
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER conflict_on_restore BEFORE INSERT ON blocks
        FOR EACH ROW EXECUTE FUNCTION conflict_on_restore()""")
    refused("Direct coinbase evidence invalid or conflicting")
    assert sql("-c", "SELECT count(*) FROM share_recovery_imports") == "0"
    assert sql("-c", "SELECT count(*) FROM blocks") == "1"
    sql("-c", "DROP TRIGGER conflict_on_restore ON blocks; DROP FUNCTION conflict_on_restore()")

    # Wait until a real importer holds the path and is blocked on PostgreSQL, not a sleep.
    with subprocess.Popen([pg / "psql", "-XAtq", "-v", "ON_ERROR_STOP=1"], env=env,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as gate:
        gate.stdin.write("BEGIN; LOCK TABLE blocks IN SHARE MODE; SELECT pg_backend_pid();\n")
        gate.stdin.flush()
        pid = int(gate.stdout.readline())
        with service(work, recover, "import.log") as first:
            try:
                wait(lambda: sql("-c", f"SELECT EXISTS(SELECT FROM pg_stat_activity WHERE "
                                 f"datname=current_database() AND {pid}=ANY(pg_blocking_pids(pid)))") == "t", first)
                refused("exclusive recovery journal ownership")
            finally:
                gate.communicate("ROLLBACK;\n", timeout=10)
            exit_code = first.wait(30)
            assert gate.returncode == 0, f"PostgreSQL lock holder exited {gate.returncode}"
            assert exit_code == 0, (work / "import.log").read_text(errors="replace")[-4000:]
    archives = list(work.glob("shares.txt.imported-*"))
    assert not journal.exists() and len(archives) == 1 and archives[0].read_bytes() == original
    assert sql("-c", "SELECT count(*) FROM share_recovery_imports") == "1"
    assert sql("-c", "SELECT count(*) FROM blocks") == "2"
    assert sql("-c", f"SELECT directsubmissionstate,directsubmissionblock FROM blocks "
               f"WHERE hash='{block}'") == "prepared|" + raw


def fill_large_template(rpc, daemon):
    # Forty independent, standard-size transactions, each spending a mature
    # regtest coinbase. Keep fixture outputs out of the three measured wallets.
    rpc("createwallet", "padding")
    destination = rpc("getnewaddress", wallet="padding")
    script = rpc("validateaddress", destination)["scriptPubKey"]
    rpc("unloadwallet", "padding")
    assert len(script) == 50
    coins = rpc("listunspent", "100", wallet="pool")
    assert len(coins) >= 40
    count, dust, fee = 2820, 600, 110_000
    expected = set()
    for coin in coins[:40]:
        amount = int(coin["amount"] * 100_000_000)
        outpoint = bytes.fromhex(coin["txid"])[::-1] + coin["vout"].to_bytes(4, "little")
        # Version 2, one unsigned input, CompactSize output count, locktime 0.
        raw = ("0200000001" + outpoint.hex() + "00fffffffffd" + (count + 1).to_bytes(2, "little").hex()
               + (dust.to_bytes(8, "little").hex() + "19" + script) * count
               + (amount - count * dust - fee).to_bytes(8, "little").hex() + "19" + script + "00000000")
        signed = rpc("signrawtransactionwithwallet", wallet="pool", stdin=raw)
        assert signed["complete"]
        expected.add(rpc("sendrawtransaction", stdin=signed["hex"]))
    assert len(expected) == 40
    # BCHN may still serve the cached template from the first solve. Do not
    # start the pool until it can issue work containing every fixture tx.
    wait(lambda: {tx["txid"] for tx in rpc("getblocktemplate")["transactions"]} == expected, daemon)
    return len(expected) * fee


def run(work, scenario, large_block=False):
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
                        "-allowunconnectedmining", "-rpcbind=127.0.0.1",
                        "-blockmaxsize=3900000"], "node.log") as daemon:
        def rpc(*params, wallet=None, stdin=None):
            path = [f"-rpcwallet={wallet}"] if wallet else []
            if stdin is not None:
                path.append("-stdin")  # Signed transaction hex exceeds the OS argument limit.
            value = subprocess.check_output([node.with_name("bitcoin-cli"), *args, *path, "-rpcwait", *params],
                                            input=stdin, timeout=20, text=True).strip()
            return json.loads(value, parse_float=Decimal) if value.startswith(("{", "[")) else value

        for name in ("pool", "finder", "fee"):
            rpc("createwallet", name)
        pool, miner, fee = [rpc("getnewaddress", wallet=name) for name in ("pool", "finder", "fee")]
        # Stay below the first regtest halving even with a second solve.
        rpc("generatetoaddress", "145" if large_block else "110", pool)
        if large_block and scenario != "recovery":
            large_fees = fill_large_template(rpc, daemon)
        else:
            rpc("sendtoaddress", pool, "1", wallet="pool")
        user, rpc_password = (work / "regtest/.cookie").read_text().strip().split(":", 1)
        cfg = {
            "api": {"enabled": False},
            "clusterName": "cash-lab", "logging": {"level": "info", "enableConsoleLog": True},
            "persistence": {"postgres": {"host": cs["Host"], "port": int(cs["Port"]), "database": db,
                                         "user": db, "password": password}},
            "paymentProcessing": {"enabled": True, "interval": 5},
            "shareRecoveryFile": str(work / "shares.txt"), "shareRecoveryStateDirectory": str(work / "state"),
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

        def no_ordinary_effects():
            for table in ("balances", "balance_changes", "payments", "payment_batches"):
                assert sql("-c", f"SELECT count(*) FROM {table}") == "0", table

        def verify_large(block, tx, amounts, *, direct=True):
            accepted = rpc("getblock", block, "1")
            raw = rpc("getblock", block, "0")
            assert rpc("getbestblockhash") == block
            assert 3_800_000 <= accepted["size"] == len(raw) // 2 <= 3_900_000
            assert len(accepted["tx"]) == 41
            assert accepted["tx"][0] == digest(bytes.fromhex(tx))[::-1].hex()
            assert sum(amounts) == 5_000_000_000 + large_fees
            if direct:
                assert sql("-c", f"SELECT directsubmissionblock FROM blocks WHERE hash='{block}'") == raw
                no_ordinary_effects()
            print(f"Large block {block} bytes={accepted['size']} txid={accepted['tx'][0]} "
                  f"outputs={list(map(int, amounts))}")

        if scenario == "header-only":
            with temporary_rpc_outage(rpc_port) as (proxy, state, dropped), restart(True, proxy) as server:
                with wait(connect, server) as sock, connect() as peer:
                    state["method"] = "header"
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee)
                    assert dropped.wait(10)
                    rpc("submitheader", state["header"])
                    assert rpc("getblockheader", block)["hash"] == block
                    before = state["submits"]
                    state["method"] = None
                    wait(lambda: rpc("getbestblockhash") == block, server)
                    wait(lambda: sql("-c", "SELECT directsubmissionstate FROM blocks") == "observed-active", server)
                    assert state["submits"] == before + 1
                    if large_block:
                        verify_large(block, tx, amounts)
                    no_ordinary_effects()
                    print(f"Recovered header-only block {block} without restart; txid={digest(bytes.fromhex(tx))[::-1].hex()}")
            return

        if scenario == "outage":
            settings = cfg["pools"][0]
            settings["varDiffIdleSweepInterval"] = 1
            settings["ports"][listener].update(difficulty=4e-10, varDiff=dict(
                minDiff=1e-10, targetTime=15, retargetTime=5, variancePercent=30))
            other = rpc("getnewaddress", wallet="finder")
            with temporary_rpc_outage(rpc_port) as (proxy, outage, failed), restart(True, proxy) as server:
                with wait(connect, server) as sock:
                    stream, login, extra, extra2, work_job = authorized_job(sock, miner, retry_unavailable=True)
                    assert work_job[4], "expected fee-bearing job before RPC outage"
                    coinbase = work_job[2] + extra + extra2 + work_job[3]
                    outputs = rpc("decoderawtransaction", coinbase)["vout"]
                    amounts = [output["value"] * 100_000_000 for output in outputs]

                    def refused_new_work():
                        with wait(connect, server) as newcomer, newcomer.makefile("rwb", buffering=0) as peer:
                            request(peer, 1, "mining.subscribe", ["BCH-lab/1"])
                            peer.write(json.dumps(dict(id=2, method="mining.authorize",
                                                       params=[miner + ".new", "x"])).encode() + b"\n")
                            while True:
                                answer = json.loads(peer.readline(65536))
                                assert answer.get("method") != "mining.notify"
                                if answer.get("id") == 2:
                                    assert answer.get("result") is not True
                                    assert "work temporarily unavailable" in answer["error"]["message"]
                                    return

                    def check_job(job, address):
                        raw = job[2] + extra + extra2 + job[3]
                        decoded = rpc("decoderawtransaction", raw)["vout"]
                        assert decoded[0]["scriptPubKey"]["hex"] == rpc("validateaddress", address)["scriptPubKey"]
                        return raw, [o["value"] * 100_000_000 for o in decoded]

                    def switch(number, success):
                        stream.write(json.dumps(dict(id=number, method="mining.authorize",
                                                     params=[other + ".second", "x"])).encode() + b"\n")
                        while True:
                            answer = json.loads(stream.readline(65536))
                            if answer.get("method") == "mining.notify":
                                check_job(answer["params"], miner)
                            if answer.get("id") == number:
                                assert (answer.get("result") is True) == success
                                if not success:
                                    assert answer["error"]["message"] == "work temporarily unavailable"
                                return

                    for method in ("*", "getnetworkinfo", "getblocktemplate"):
                        outage["code"] = -100 if method == "getnetworkinfo" else -28
                        outage["method"] = method
                        assert failed.wait(10), f"pool did not try {method} during outage"
                        if outage["code"] == -100:
                            wait(lambda: outage["disabled"] >= 4, server)
                        time.sleep(0.5)  # let the consumer observe the injected response
                        assert server.poll() is None
                        refused_new_work()
                        switch(7, False)
                        if method == "getblocktemplate":
                            # Longer than both an idle retarget and a forced rebroadcast.
                            time.sleep(28)
                            switch(8, False)
                            block, tx, _ = submit(stream, login, extra2, work_job, coinbase, amounts, rpc)
                            wait(lambda: rpc("getbestblockhash") == block, server)
                        outage["method"] = None
                        failed.clear()
                        # Recovery must re-admit work without replacing the
                        # first connection's immutable accepted-job history.
                        while True:
                            message = json.loads(stream.readline(65536))
                            if message.get("method") == "mining.notify":
                                check_job(message["params"], miner)
                                break
                    switch(9, True)
                    while True:
                        message = json.loads(stream.readline(65536))
                        if message.get("method") == "mining.notify":
                            job = message["params"]
                            raw, paid = check_job(job, other)
                            break
                    second, _, _ = submit(stream, other + ".second", extra2, job, raw, paid, rpc)
                    stream.close()
                wait(lambda: sql("-c", "SELECT count(*) FROM blocks WHERE directsubmissionstate='observed-active'") == "2", server)
                for found, finder, award in ((block, miner, amounts[0]), (second, other, paid[0])):
                    output = rpc("getblock", found, "2")["tx"][0]["vout"][0]
                    script = rpc("validateaddress", finder)["scriptPubKey"]
                    assert output["value"] * 100_000_000 == award and output["scriptPubKey"]["hex"] == script
                    assert sql("-c", f"SELECT miner,directminerscriptpubkey,directminerrewardsatoshis FROM blocks WHERE hash='{found}'") == f"{finder}|{script}|{int(award)}"
                no_ordinary_effects()
                assert (work / "pool.log").read_text().count("BCHN RPC expired or disabled (-100)") == 1
                print(f"VarDiff outage: original finder {block}, authorized replacement {second}; no wallet accounting")
            return

        if scenario == "recovery":
            with restart(True, rpc_port) as server:
                with wait(connect, server) as sock, connect() as peer:
                    first, _, _ = solve(sock, peer, miner, rpc, fee)
                wait(lambda: sql("-c", "SELECT directsubmissionstate FROM blocks") == "observed-active", server)
            if large_block:
                large_fees = fill_large_template(rpc, daemon)
            else:
                extra = rpc("sendtoaddress", pool, "1", wallet="pool")
                wait(lambda: any(t["txid"] == extra for t in rpc("getblocktemplate")["transactions"]), daemon)
            journal = work / "shares.txt"
            with restart(True, rpc_port) as server:
                with wait(connect, server) as sock, connect() as peer:
                    sql("-c", """CREATE FUNCTION fail_reservation() RETURNS trigger LANGUAGE plpgsql AS
                        $$ BEGIN RAISE EXCEPTION 'lab reservation outage' USING ERRCODE='40001'; END $$;
                        CREATE TRIGGER fail_reservation BEFORE INSERT ON blocks
                        FOR EACH ROW EXECUTE FUNCTION fail_reservation()""")
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee, disconnect=True)
                    wait(lambda: rpc("getbestblockhash") == block, server)
            sql("-c", "DROP TRIGGER fail_reservation ON blocks; DROP FUNCTION fail_reservation()")
            raw = rpc("getblock", block, "0")
            assert block not in database() and raw in journal.read_text()
            target = restore_snapshot(work, pg, env, sql, rpc, dict(pool=pool, finder=miner, fee=fee), block)
            race_import(work, command, pg, env, sql, target, block, raw)
            for direct in (True, False):
                with restart(direct, rpc_port) as server:
                    with wait(connect, server):
                        pass
                    wait(lambda: sql("-c", "SELECT count(*) FROM blocks WHERE settlementmode='coinbase-direct' "
                                     "AND directsubmissionstate='observed-active'") == "2", server)
            assert sql("-c", "SELECT hash FROM blocks ORDER BY blockheight").splitlines() == [first, block]
            if large_block:
                verify_large(block, tx, amounts)
            assert sql("-c", "SELECT (SELECT count(*) FROM balances)+(SELECT count(*) FROM payments)"
                       "+(SELECT count(*) FROM payment_batches)") == "0"
            print(f"Restored backups; refused wrong ledger, chain and concurrent import; "
                  f"recovered {block} txid={digest(bytes.fromhex(tx))[::-1].hex()} outputs={list(map(int, amounts))}")
            return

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

            def verify_ledger(credits, paid, txid=None):
                # Compare complete row sets, not just totals: a transfer of
                # liability between the two historical payees must fail.
                def rows(query):
                    return [line.split("|") for line in sql("-c", query).splitlines()]

                def entries(query):
                    return sorted((pid, address, Decimal(amount)) for pid, address, amount in rows(query))

                expected = sorted(("cash", a, value - paid.get(a, 0)) for a, value in credits.items())
                balances = entries("SELECT poolid,address,amount FROM balances")
                assert balances == expected, "payee residual"
                changes = [("cash", a, value) for a, value in credits.items()]
                changes.extend(("cash", a, -value) for a, value in paid.items())
                assert entries("SELECT poolid,address,amount FROM balance_changes") == sorted(changes), "payee history"

                # Active fee recipients have a debit and wallet output, but
                # only the historical finder gets a public payment record.
                payments = rows("SELECT poolid,address,amount,transactionconfirmationdata FROM payments")
                assert [(p, a, Decimal(v), t) for p, a, v, t in payments] == (
                    [("cash", old, paid[old], txid)] if paid else []), "finder payment"
                assert rows("SELECT poolid,transactionconfirmationdata FROM payment_batches") == (
                    [["cash", txid]] if paid else []), "wallet batch"
                return {address: value for _, address, value in balances}

            with restart(False, rpc_port) as server:
                with wait(connect, server) as sock:
                    stream, login, extra, extra2, work_job = authorized_job(sock, old)
                    assert work_job[4], "expected fee-bearing custodial template"
                    coinbase = work_job[2] + extra + extra2 + work_job[3]
                    output, = rpc("decoderawtransaction", coinbase)["vout"]
                    assert output["scriptPubKey"]["hex"] == rpc("validateaddress", pool)["scriptPubKey"]
                    award = output["value"]
                    historical, _, _ = submit(stream, login, extra2, work_job, coinbase, [award], rpc)
                    stream.close()
                wait(lambda: state() == "pending|ordinary", server)
                if large_block:
                    verify_large(historical, coinbase, [award * 100_000_000], direct=False)

            rpc("sendtoaddress", pool, "1", wallet="pool")
            with restart(True, rpc_port) as server:
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee)
                wait(lambda: state() == "pending|ordinary\npending|coinbase-direct", server)
                rpc("generatetoaddress", "101", pool)
                wait(lambda: state() == "confirmed|ordinary\nconfirmed|coinbase-direct", server)
                # Custodial credits preserve fractions of a satoshi on the
                # 12-place ledger. Direct coinbase flooring does not apply.
                expected_credits = {old: award * Decimal("0.98"), fee: award * Decimal("0.02")}
                credits = verify_ledger(expected_credits, {})

            # Only the disposable cluster, after confirming the historical
            # liability and both immutable modes. No real wallets or funds.
            assert sql("-c", "SELECT miningcore_payout_control.set_paused(false,1,'disposable BCH regtest only')") == "2"
            with restart(True, rpc_port) as server:
                txid = wait(lambda: sql("-c", "SELECT transactionconfirmationdata FROM payments"), server)
                assert len(txid) == 64 and len(bytes.fromhex(txid)) == 32
                sent_tx = rpc("gettransaction", txid, wallet="pool")
                decoded = rpc("decoderawtransaction", sent_tx["hex"])
                assert decoded["txid"] == txid
                scripts = {a: rpc("validateaddress", a)["scriptPubKey"] for a in (old, fee, miner)}
                assert len(set(scripts.values())) == 3
                paid = {}
                for address, script in scripts.items():
                    matches = [o["value"] for o in decoded["vout"] if o["scriptPubKey"]["hex"] == script]
                    if address == miner:
                        assert not matches, "direct finder received a wallet payment"
                        continue
                    # The bundled BCH wallet path truncates each payout to four places.
                    expected = credits[address].quantize(Decimal("0.0001"), rounding=ROUND_DOWN)
                    assert expected > 0 and matches == [expected], "wrong historical payout"
                    paid[address] = matches[0]
                residuals = verify_ledger(credits, paid, txid)
                rpc("generatetoaddress", "1", pool)

            with restart(False, rpc_port) as server:
                with wait(connect, server):
                    pass
                time.sleep(11)  # two payout intervals
                assert server.poll() is None
                assert verify_ledger(credits, paid, txid) == residuals
                assert state() == "confirmed|ordinary\nconfirmed|coinbase-direct"
                for label, address in (("finder", old), ("fee", fee)):
                    print(f"Historical {label} BCH: credit={credits[address]:.12f} paid={paid[address]:.12f} "
                          f"residual={residuals[address]:.12f}")
                sent = sum(paid.values())
                residual = sum(residuals.values())
                assert sent + residual == award
                print(f"Cutover and rollback: historical txid={txid} sent={sent} residual={residual} direct payments=0")
            return

        if scenario in ("lost-reply", "lost-side"):
            with lost_reply(rpc_port) as (proxy, accepted), restart(True, proxy) as server:
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee, disconnect=True)
                    assert accepted.wait(15), "no submitblock at the relay"
                    # Crash at acceptance, while the relay still holds the reply.
                    # Reading a multi-MB block first gives periodic reconciliation
                    # time to observe it, bypassing the prepared-row restart case.
                    server.kill()
                    server.wait(10)
                txid = digest(bytes.fromhex(tx))[::-1].hex()
                assert rpc("getblock", block, "1")["tx"][0] == txid
                raw = rpc("getblock", block, "0")
                assert sql("-c", "SELECT directsubmissionstate,directsubmissionblock FROM blocks") == "prepared|" + raw
            recover_owner(server)
            side = scenario == "lost-side"
            if side:
                rpc("invalidateblock", block)
                rival = rpc("generatetoaddress", "2", pool)[0]
            with temporary_rpc_outage(rpc_port) as (proxy, state, _):
                for attempt in range(2):
                    with restart(True, proxy) as server:
                        with wait(connect, server):
                            pass
                        expected_status = "orphaned" if side else "pending"
                        wait(lambda: sql("-c", "SELECT status,directsubmissionstate FROM blocks") ==
                             expected_status + "|observed-active", server)
                        assert sql("-c", "SELECT directsubmissionblock FROM blocks") == raw
                        if side and attempt == 1:
                            rpc("reconsiderblock", block)
                            rpc("invalidateblock", rival)
                            wait(lambda: rpc("getbestblockhash") == block, server)
                            sql("-c", "BEGIN; SET LOCAL miningcore.direct_settlement_update='on'; "
                                "UPDATE blocks SET directsettlementlastchecked=NULL; COMMIT")
                            wait(lambda: sql("-c", "SELECT status FROM blocks") == "pending", server)
                        time.sleep(11)
                        assert state["submits"] == 0
                        no_ordinary_effects()
                print(f"Recovered {scenario} after two restarts: {block} txid={txid} resubmissions=0")
        else:
            with service(work, command, "pool.log") as server:
                if os.environ.get("BCH_LAB_HARDWARE_PORT"):
                    with wait(connect, server):
                        pass
                    return hardware(listener, miner, fee, rpc, sql)
                with wait(connect, server) as sock, connect() as peer:
                    block, tx, amounts = solve(sock, peer, miner, rpc, fee)
                assert rpc("getblock", block, "1")["tx"][0] == digest(bytes.fromhex(tx))[::-1].hex()
        expected = f"|coinbase-direct|{miner}|{block}|{int(amounts[0])}"
        assert database() == "pending" + expected
        if large_block:
            verify_large(block, tx, amounts)

        # A compatible rollback changes only future jobs.
        rpc("generatetoaddress", "101", pool)
        with temporary_rpc_outage(rpc_port) as (proxy, state, _), restart(False, proxy) as server:
            wait(lambda: database() == "confirmed" + expected, server)
            txid = digest(bytes.fromhex(tx))[::-1].hex()
            lookups = state["lookups"].copy()
            assert lookups[:2] == [("getblock", [block, 1]), ("getrawtransaction", [txid, True, block])]
            assert all(call in lookups[:2] for call in lookups)
            assert not state["submits"]
            assert sql("-c", "SELECT (SELECT count(*) FROM balances)+(SELECT count(*) FROM payments)") == "0"
            for name, amount in zip(("finder", "fee"), amounts):
                assert Decimal(rpc("getbalance", wallet=name)) * 100_000_000 == amount
            print(f"BCHN accepted {block} txid={digest(bytes.fromhex(tx))[::-1].hex()} "
                  f"finder={int(amounts[0])} fee={int(amounts[1])} balances=0 payments=0")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--large-block", action="store_true", help="solve a 3.8–3.9 MB regtest block")
    parser.add_argument("--scenario", choices=("normal", "prefix", "lost-reply", "lost-side", "header-only", "cutover", "recovery", "outage"), default="normal")
    options = parser.parse_args()
    if options.large_block and options.scenario not in ("normal", "lost-reply", "header-only", "recovery", "cutover"):
        parser.error("unsupported large-block scenario")
    if (options.large_block or options.scenario != "normal") and os.environ.get("BCH_LAB_HARDWARE_PORT"):
        parser.error("software scenarios require BCH_LAB_HARDWARE_PORT unset")
    with tempfile.TemporaryDirectory(prefix="bch-direct-") as directory:
        run(Path(directory), options.scenario, options.large_block)
