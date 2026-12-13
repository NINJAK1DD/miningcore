#!/usr/bin/env python3
"""Exercise -rs with two private socket-only physical copies at the same port."""
import base64
import hashlib
from datetime import datetime, timezone
import json
import re
import os
from pathlib import Path
import select
import secrets
import shutil
import socket
import socketserver
import threading
import subprocess
import sys
import tempfile
from contextlib import contextmanager, ExitStack
from uuid import uuid4


@contextmanager
def local_tcp_route(alias, port, addresses=None, container=None):
    """Route each new loopback connection; established test sessions stay attached."""
    class Route(socketserver.BaseRequestHandler):
        def handle(self):
            with ExitStack() as stack:
                if not addresses:
                    backend = stack.enter_context(socket.socket(socket.AF_UNIX))
                    backend.connect(str(alias / f".s.PGSQL.{port}"))
                elif not container:
                    backend = stack.enter_context(socket.create_connection((addresses[alias.resolve()], int(port))))
                else:
                    # The compatibility container has no external network. Bridge its
                    # private loopback stream over docker exec, without publishing a port.
                    backend, child = socket.socketpair()
                    stack.enter_context(backend)
                    with child:
                        proc = subprocess.Popen(["docker", "exec", "-i", container, "bash", "-c",
                            'exec 3<>"/dev/tcp/$1/$2" 4<&0 || exit 1; cat <&3 & r=$!; cat <&4 >&3 & w=$!; wait -n; kill "$r" "$w" 2>/dev/null || :; wait', "sh",
                            addresses[alias.resolve()], port], stdin=child, stdout=child)
                    def finish():
                        backend.shutdown(socket.SHUT_RDWR)
                        try:
                            proc.wait(timeout=5)
                        except subprocess.TimeoutExpired:
                            proc.kill()
                            proc.wait()
                    stack.callback(finish)
                peers = {self.request: backend, backend: self.request}
                while True:
                    readable, _, _ = select.select(list(peers), [], [], 60)
                    if not readable:
                        return
                    for src in readable:
                        data = src.recv(65536)
                        if not data:
                            return
                        peers[src].sendall(data)

    with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Route) as server:
        server.daemon_threads = True
        thread = threading.Thread(target=server.serve_forever)
        thread.start()
        try:
            yield server.server_address[1]
        finally:
            server.shutdown()
            thread.join()


def main(app, pg):
    if os.geteuid() == 0:
        raise RuntimeError("Run as the ordinary lab user")
    root = Path(__file__).resolve().parents[2]
    with tempfile.TemporaryDirectory(prefix="mc-rs-", dir="/tmp") as tmp, ExitStack() as cleanup:
        work = Path(tmp)
        # In compatibility CI use the exact local image already running the service.
        # Only the disposable cluster directories and read-only installer SQL are shared.
        prefix = []
        image = os.environ.get("MININGCORE_SOCKET_TEST_IMAGE")
        if image:
            if not re.fullmatch(r"sha256:[a-f0-9]{64}", image):
                raise ValueError("Expected the local PostgreSQL service image ID")
            passwd = work / "passwd"
            passwd.write_text(f"lab:x:{os.getuid()}:{os.getgid()}:lab:{tmp}:/bin/sh\n")
            sql_dir = root / "src/Miningcore/Persistence/Postgres/Scripts"
            cid = subprocess.check_output(["docker", "run", "-d", "--pull=never", "--network=none",
                "--user", f"{os.getuid()}:{os.getgid()}", "-v", f"{work}:{work}",
                "-v", f"{sql_dir}:{sql_dir}:ro", "-v", f"{passwd}:/etc/passwd:ro",
                "--entrypoint", "sleep", image, "infinity"], text=True).strip()
            cleanup.callback(subprocess.run, ["docker", "rm", "-fv", cid], check=True)
            prefix = ["docker", "exec", "-i", "-e", f"PGPASSFILE={work / 'admin.pgpass'}", cid]
        original, copy = work / "original", work / "copy"
        src, dst = work / "a", work / "b"
        src.mkdir()
        dst.mkdir()
        # A runner may already have PostgreSQL on *:5432. Probe a free port;
        # the two servers bind only private loopback addresses, never '*'.
        with socket.socket() as available:
            available.bind(("", 0))
            port = str(available.getsockname()[1])
        journal = work / "input.txt"
        cfg = work / "config.json"
        admin_password = secrets.token_hex(32)
        password = secrets.token_hex(32)
        def private_file(path, content):
            with os.fdopen(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "w") as out:
                out.write(content)
        private_file(work / "bootstrap", admin_password + "\n")
        private_file(work / "admin.pgpass", f"*:*:postgres:postgres:{admin_password}\n")
        admin_env = dict(os.environ, PGPASSFILE=str(work / "admin.pgpass"))
        app_env = dict(os.environ, PGPASSWORD=password, MININGCORE_SOCKET_TEST_PORT=port)
        subprocess.run([*prefix, pg / "initdb", "-D", original, "-U", "postgres", "-A", "scram-sha-256",
                        "--pwfile", work / "bootstrap", "--no-locale"],
                       check=True, stdout=subprocess.DEVNULL)

        @contextmanager
        def server(data, sock, tcp=False):
            ctl = [*prefix, pg / "pg_ctl", "-D", data, "-w"]
            address = "127.0.0.1" if tcp is True else tcp or "''"
            subprocess.run([*ctl, "-l", data / "test.log", "-o", f"-c listen_addresses={address} -p {port} -k {sock}",
                            "start"], check=True, stdout=subprocess.DEVNULL)
            try:
                yield
            finally:
                subprocess.run([*ctl, "-m", "fast", "stop"], check=True, stdout=subprocess.DEVNULL)

        def sql(sock, *args, input=None):
            return subprocess.check_output([*prefix, pg / "psql", "-XAtq", "-v", "ON_ERROR_STOP=1",
                                           "-h", sock, "-p", port, "-U", "postgres", "-d", "postgres",
                                           *args], text=True, env=admin_env, input=input).strip()

        # Build independent wire-format fixtures. A ledger approval alone
        # cannot prove which reward terms applied to a candidate.
        def policy(side, scheme="PPS"):
            def digest(fields):
                return hashlib.sha256(json.dumps(fields, separators=(",", ":")).encode()).hexdigest().upper()

            def terms(pool, coin):
                return f"ordinary-v2:{scheme}:" + digest(dict(
                    Id=pool, Coin=coin, Scheme=scheme, Factor="0", Finder="0", Recipients=[]))

            return f"merged-v2:{side}:" + digest(dict(
                Parent=terms("ltc-solo", "LTC"), Auxiliary=terms("doge-solo", "DOGE"),
                RouteRevision=1, RequireAuxAddress=True))

        def write_config(sock, approval=None):
            pools = [("test", "bitcoin"), ("beam-journal", "beam"), ("ltc-solo", "litecoin"),
                     ("doge-solo", "dogecoin"), ("prop-recovery","litecoin")]
            if journal.name == "pearl-single.txt":  # Offline attribution only; other commands use live-schema profiles.
                pools.append(("pearl-recovery","pearl"))
            entries = [{"id": name, "coin": coin, "daemons": [], "ports": {}} for name, coin in pools]
            scheme = "SOLO" if journal.name in ("solo-schema.txt", "marked-solo.txt") else "PPS"
            for entry in entries:
                if entry["id"] in ("ltc-solo", "doge-solo"):
                    entry["paymentProcessing"] = dict(enabled=True, payoutScheme=scheme)
                if entry["id"] == "ltc-solo":
                    entry["mergedMining"] = dict(enabled=True, auxPoolId="doge-solo", routeRevision=1, requireAuxAddress=True)
            cfg.write_text(json.dumps({"pools": entries,
                "shareRecoveryFile": str(work / "active.txt"), "shareRecoveryStateDirectory": str(work / "state"),
                "persistence": {"postgres": {"host": str(sock), "port": int(port), "database": "postgres",
                                            "user": "miningcore", "password": password,
                                            **({"mergedMiningLedger": approval} if approval else {})}}}))

        def recover(sock, success, *options, approval=None):
            write_config(sock, approval)
            p = subprocess.run(["dotnet", str(app), "-c", str(cfg), "-rs", str(journal), *options], cwd=root,
                               capture_output=True, text=True, timeout=60)
            if (p.returncode == 0) != success:
                raise RuntimeError((p.stdout + p.stderr).replace(password, "[redacted]"))
            return (p.stdout + p.stderr).replace(password, "[redacted]")

        def inspect(sock, approval=None):
            output = recover(sock, True, "--rebind-recovery-ledger", "inspect", approval=approval)
            return re.search(r"confirmation=([A-F0-9]{64})", output)[1]

        def merged_approval(sock):
            write_config(sock)
            output = subprocess.check_output(["dotnet", str(app), "-c", str(cfg), "--inspect-merged-ledger"],
                                             cwd=root, text=True, timeout=30)
            fingerprint, = re.findall(r"(?m)^[0-9a-f]{64}$", output)
            return fingerprint

        with server(original, src):
            sql(src, "-f", "-", input=f"CREATE ROLE miningcore LOGIN PASSWORD '{password}'; GRANT CREATE ON SCHEMA public TO miningcore;")
            sql(src, "-1", "-f", root / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")
            sql(src, "-c", "SET miningcore.wallet_control_app_role='miningcore'",
                "-f", root / "src/Miningcore/Persistence/Postgres/Scripts/add_wallet_payout_control.sql")
        # Clean physical copy, including all OIDs. Do not copy a running cluster.
        shutil.copytree(original, copy)
        addresses = {src: "127.74.53.11", dst: "127.74.53.12"}
        for data in (original, copy):
            hba = data / "pg_hba.conf"
            hba.write_text("host postgres miningcore 127.0.0.0/8 scram-sha-256\nhost all all 127.0.0.0/8 reject\n" + hba.read_text())
        with server(original, src, addresses[src]), server(copy, dst, addresses[dst]):
            journal.write_text(json.dumps({"poolId": "test", "miner": "miner", "ipAddress": "127.0.0.1",
                                           "blockHeight": 1, "difficulty": 1, "networkDifficulty": 1,
                                           "created": "2026-01-01T00:00:00Z"}) + "\n")
            counts = "SELECT (SELECT count(*) FROM shares WHERE poolid='test'),(SELECT count(*) FROM share_recovery_imports)"
            sql(src, "-c", "ALTER TABLE shares ADD CONSTRAINT pause_import CHECK(false)")
            alias = work / "selected"
            alias.symlink_to(src, target_is_directory=True)
            recover(alias, False)
            if "pause_import" not in (original / "test.log").read_text():
                raise RuntimeError("Import did not reach the simulated transaction failure: " + (original / "test.log").read_text())
            marker, = [p for p in (work / "state").rglob("*") if p.is_file()
                       and p.read_bytes().startswith(b"miningcore-share-recovery-import-v6")]
            saved = marker.read_bytes()
            source = journal.read_bytes()
            if sql(src, "-c", counts) != "0|0":
                raise RuntimeError("Failed import committed rows")
            sql(src, "-c", "ALTER TABLE shares DROP CONSTRAINT pause_import")
            # Same short parent and same marker, but the final socket entry names the copy.
            leaf = src / (".s.PGSQL." + port)
            parked = src / "saved.sock"
            leaf.rename(parked)
            try:
                leaf.symlink_to(dst / leaf.name)
                recover(src, False)
                if sql(dst, "-c", counts) != "0|0" or marker.read_bytes() != saved or journal.read_bytes() != source:
                    raise RuntimeError("Redirected socket file advanced the interrupted import")
            finally:
                leaf.unlink(missing_ok=True)
                parked.rename(leaf)
            # No symlink: the original directory now contains the other server's real socket.
            leaf.rename(parked)
            try:
                (dst / leaf.name).rename(leaf)
                try:
                    recover(src, False)
                    if sql(src, "-c", counts) != "0|0" or marker.read_bytes() != saved or journal.read_bytes() != source:
                        raise RuntimeError("Same-path copy advanced the interrupted import")
                finally:
                    leaf.rename(dst / leaf.name)
            finally:
                parked.rename(leaf)
            sql(src, "-c", "SELECT miningcore_payout_control.set_paused(false,1,'fixture')")
            sql(dst, "-c", """INSERT INTO balances(poolid,address,amount,created,updated)
                VALUES('socket-payout','copy-only',9,now(),now());
                INSERT INTO miningcore_beam_control.holds VALUES('public','socket-payout','proof','claim')""")
            alias.unlink()
            alias.symlink_to(dst, target_is_directory=True)
            recover(alias, False)
            recover(dst, False)
            host = root / "src/Miningcore.Tests.ProcessHost/bin/Debug/net10.0/Miningcore.Tests.ProcessHost.dll"
            v3 = subprocess.check_output(["dotnet", host, "socket-ledger-probe", alias, src, dst,
                                          saved.split(b"ledger=")[1].strip().decode()], env=app_env, text=True, timeout=60).strip()
            if not re.fullmatch(r"[a-f0-9]{64}", v3):
                raise RuntimeError("Missing historical endpoint witness")
            with local_tcp_route(alias, port) as routed_port:
                # TCP terminating on a Unix socket cannot supply a TCP journal witness.
                refused = subprocess.run(["dotnet", host, "tcp-ledger-probe", alias, src, dst, str(routed_port)],
                                         env=app_env, capture_output=True, text=True, timeout=60)
                if refused.returncode == 0 or "TCP proxy with a Unix-socket backend" not in refused.stderr:
                    raise RuntimeError("Unwitnessed TCP relay did not refuse payout ownership")
            with local_tcp_route(alias, port, addresses, cid if image else None) as routed_port:
                # Only the original refuses this miner's startup reservation. The
                # unchanged physical copy is writable but cannot establish its identity.
                sql(src, "-c", "ALTER TABLE beam_receipt_gate ADD CHECK(poolid <> 'cold-split-beam')")
                for sock, recipient in ((src, "original-only"), (dst, "copy-only")):
                    sql(sock, "-c", f"""INSERT INTO balances(poolid,address,amount,created,updated)
                        VALUES('tcp-payout','{recipient}',3,now(),now())""")
                subprocess.run(["dotnet", host, "tcp-ledger-probe", alias, src, dst, str(routed_port)],
                               env=app_env, check=True, timeout=60)
                for sock in (src, dst):
                    if sql(sock, "-c", """SELECT (SELECT count(*) FROM payments WHERE poolid='tcp-payout'),
                        (SELECT count(*) FROM payment_batches WHERE poolid='tcp-payout'),
                        (SELECT amount::int FROM balances WHERE poolid='tcp-payout')""") != "0|0|3":
                        raise RuntimeError("Misrouted post-send debit committed")
                if sql(dst, "-c", """SELECT (SELECT count(*) FROM shares WHERE poolid='split-beam'),
                    (SELECT count(*) FROM beam_journal_receipts WHERE poolid='split-beam'),
                    (SELECT count(*) FROM beam_receipt_gate WHERE poolid IN ('split-beam','cold-split-beam'))""") != "0|0|0":
                    raise RuntimeError("Split Beam intake credited the writable copy")
                if sql(src, "-c", "SELECT count(*) FROM miningcore_payout_control.batches WHERE pool_id='tcp-payout' AND completed IS NULL") != "1":
                    raise RuntimeError("Uncertain original batch was not retained")
            if marker.read_bytes() != saved or journal.read_bytes() != source or sql(dst, "-c", counts) != "0|0":
                raise RuntimeError("Copy changed the manifest, journal or pending state")
            if sql(dst, "-c", """SELECT (SELECT count(*) FROM shares WHERE poolid IN ('socket-dispute','socket-payout')),
                (SELECT count(*) FROM beam_proof_claims WHERE poolid='socket-dispute'),
                (SELECT count(*) FROM beam_receipt_windows WHERE poolid IN ('socket-dispute','socket-payout'))""") != "0|0|0":
                raise RuntimeError("Acknowledged Beam work was recorded on the copy")
            if sql(dst, "-c", "SELECT count(*) FROM miner_settings WHERE poolid='socket-payout'") != "0":
                raise RuntimeError("Admin changed payment thresholds on the copy")
            if sql(dst, "-c", "SELECT count(*) FROM beam_receipt_gate WHERE poolid='tcp-resume'") != "0":
                raise RuntimeError("Beam resume probe wrote to the copy")
            payout_counts = """SELECT (SELECT count(*) FROM payments WHERE poolid='socket-payout'),
                (SELECT count(*) FROM payment_batches WHERE poolid='socket-payout'),
                (SELECT sum(amount) FROM balances WHERE poolid='socket-payout')::int"""
            if sql(src, "-c", payout_counts) != "1|1|0" or sql(dst, "-c", payout_counts) != "0|0|9":
                raise RuntimeError("Wallet payment or debit did not stay on the original ledger")
            # v4 used a null socket address. Even the original cannot identify this
            # old marker safely; never auto-upgrade it from the candidate connection.
            old = sql(src, "-c", """SELECT 'shares:'||encode(sha256(convert_to(jsonb_build_array(
                inet_server_addr(),current_setting('port'),current_database(),
                (SELECT oid::text FROM pg_database WHERE datname=current_database()),
                'public'::regnamespace::oid::text,'shares'::regclass::oid::text,
                'share_recovery_imports'::regclass::oid::text)::text,'UTF8')),'hex')""")
            legacy = saved.split(b"ledger=")[0].replace(b"import-v6", b"import-v4") + b"ledger=" + old.encode() + b"\n"
            marker.write_bytes(legacy)
            for sock in (src, dst):
                recover(sock, False)
                if marker.read_bytes() != legacy or journal.read_bytes() != source or sql(sock, "-c", counts) != "0|0":
                    raise RuntimeError("Ambiguous v4 marker advanced")
            v5 = sql(src, "-c", """SELECT 'shares:unix:'||encode(sha256(convert_to(jsonb_build_array(
                current_setting('unix_socket_directories'),current_setting('port'),current_database(),
                (SELECT oid::text FROM pg_database WHERE datname=current_database()),
                'public'::regnamespace::oid::text,'shares'::regclass::oid::text,
                'share_recovery_imports'::regclass::oid::text)::text,'UTF8')),'hex')""")
            old_marker = saved.split(b"ledger=")[0].replace(b"import-v6", b"import-v5") + b"ledger=" + v5.encode() + b"\n"
            marker.write_bytes(old_marker)
            recover(src, False)
            if marker.read_bytes() != old_marker or journal.read_bytes() != source or sql(src, "-c", counts) != "0|0":
                raise RuntimeError("Unwitnessed v5 marker advanced")
            marker.write_bytes(saved)
            recover(src, True)
            archive, = work.glob("input.txt.imported-*")
            if (archive.read_bytes() != source or journal.exists() or marker.exists() or
                    sql(src, "-c", counts) != "1|1" or sql(dst, "-c", counts) != "0|0"):
                raise RuntimeError("Original did not retire exactly one committed import")

            # Even a v3 matching manifest is not proof of the original socket server.
            journal.write_bytes(source)
            retired = work / "input.txt.imported-v3"
            v3marker = re.sub(rb"archivePathBase64=[^\n]+", b"archivePathBase64=" +
                              base64.b64encode(os.fsencode(retired)), saved.split(b"ledger=")[0])
            marker.parent.mkdir(parents=True, exist_ok=True)
            legacy = v3marker.replace(b"import-v6", b"import-v3") + b"ledger=" + v3.encode() + b"\n"
            marker.write_bytes(legacy)
            recover(src / ".." / src.name, False)
            if marker.read_bytes() != legacy or journal.read_bytes() != source or retired.exists() or sql(src, "-c", counts) != "1|1":
                raise RuntimeError("Unwitnessed v3 socket marker advanced")
            marker.write_bytes(saved)
        # Reopening the exact same database after a restart is ambiguous too. A
        # matching committed manifest must not authorize automatic retirement.
        with server(original, src):
            recover(src, False)
            if marker.read_bytes() != saved or journal.read_bytes() != source or sql(src, "-c", counts) != "1|1":
                raise RuntimeError("Server restart advanced a v6 marker")
            # Simulate the pending-marker crash window with an already committed
            # manifest. Both files together are ambiguous until reconciled.
            recover(src, False, "--rebind-recovery-ledger", "inspect")
            archive.rename(work / "prior-archive-evidence")
            for phase in (b"archivedurable", b"anchorretirementauthorised", b"anchorretired"):
                contradictory = saved.replace(b"phase=pending", b"phase=" + phase)
                marker.write_bytes(contradictory)
                recover(src, False, "--rebind-recovery-ledger", "inspect")
                if marker.read_bytes() != contradictory or journal.read_bytes() != source:
                    raise RuntimeError("Rebind changed contradictory durable-archive evidence")
            marker.write_bytes(saved)
            token = inspect(src)
            recover(src, True, "--rebind-recovery-ledger", token)
            if b"requireCommittedManifest=true" not in marker.read_bytes() or not list(marker.parent.glob(marker.name + ".rebind-*")):
                raise RuntimeError("Rebind did not retain the manifest requirement and audit")
            rebound = marker.read_bytes()
            contradictory = rebound.replace(b"phase=pending", b"phase=archivedurable")
            marker.write_bytes(contradictory)
            recover(src, False)
            if marker.read_bytes() != contradictory or journal.read_bytes() != source or archive.exists():
                raise RuntimeError("Ordinary resume retired a source-only durable archive")
            marker.write_bytes(rebound)
            sql(src, "-c", "UPDATE share_recovery_imports SET filename='missing'")
            recover(src, False)
            sql(src, "-c", "UPDATE share_recovery_imports SET filename='input.txt'")
            recover(src, True)
            if marker.exists() or journal.exists() or sql(src, "-c", counts) != "1|1":
                raise RuntimeError("Reconciled committed journal was replayed")

        # Native lab only: compatibility containers intentionally have no TCP route
        # from the application. Exercise a real PostgreSQL TCP listener, not a TCP
        # relay terminating on Unix (where inet_server_addr() would return NULL).
        if not image:
            with socket.socket() as available:
                available.bind(("127.0.0.1", 0))
                port = str(available.getsockname()[1])
            journal = work / "tcp-input.txt"
            source = journal_record_tcp()
            journal.write_bytes(source)
            for data in (original, copy):
                # Direct loopback is needed only for the restricted application role.
                hba = data / "pg_hba.conf"
                hba.write_text("host postgres miningcore 127.0.0.1/32 scram-sha-256\n"
                               "host all all 127.0.0.1/32 reject\n" + hba.read_text())
            with server(original, src, tcp=True):
                sql(src, "-c", "ALTER TABLE shares ADD CONSTRAINT pause_tcp CHECK(miner <> 'tcp-miner')")
                diagnostic = recover("127.0.0.1", False, approval=merged_approval("127.0.0.1"))
                pending_markers = [p for p in (work / "state").rglob("*") if p.is_file()
                           and p.read_bytes().startswith(b"miningcore-share-recovery-import-v8\n")]
                if len(pending_markers) != 1:
                    raise RuntimeError("Expected one pending TCP marker: " + diagnostic)
                marker, = pending_markers
                pending = marker.read_bytes()
                if (b"ledger=shares:tcp-live:" not in pending or not re.search(rb"(?m)^origins=a:[0-9A-F]{64}$", pending)
                        or "pause_tcp" not in (original / "test.log").read_text()):
                    raise RuntimeError("TCP import did not reach the pending transaction")
                # The identified non-PPS record now needs an accounting-table
                # witness. Even on the original instance an old root-only v7
                # marker cannot authorize this import without reconciliation.
                legacy = re.sub(rb"(?m)^origins=[^\n]+\n", b"", pending.replace(b"import-v8\n", b"import-v7\n", 1))
                marker.write_bytes(legacy)
                sql(src, "-c", "ALTER TABLE shares DROP CONSTRAINT pause_tcp")
                recover("127.0.0.1", False)
                if marker.read_bytes() != legacy or journal.read_bytes() != source or sql(src, "-c", counts) != "1|1":
                    raise RuntimeError("Under-bound v7 marker advanced an identified non-PPS import")
                marker.write_bytes(pending)
            with server(copy, dst, tcp=True):
                recover("127.0.0.1", False)
                if marker.read_bytes() != pending or journal.read_bytes() != source or sql(dst, "-c", counts) != "0|0":
                    raise RuntimeError("Same-address TCP copy advanced the pending import")
                copy_token = inspect("127.0.0.1")
            with server(original, src, tcp=True):
                recover("127.0.0.1", False, "--rebind-recovery-ledger", copy_token)
                sql(src, "-c", """INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                    VALUES('test','tcp-miner','',2,1,1,'2026-01-02T00:00:00Z')""")
                recover("127.0.0.1", False, "--rebind-recovery-ledger", "inspect")
                sql(src, "-c", "DELETE FROM shares WHERE miner='tcp-miner'")
                token = inspect("127.0.0.1")
                recover("127.0.0.1", True, "--rebind-recovery-ledger", token)
                if not journal.exists() or sql(src, "-c", counts) != "1|1":
                    raise RuntimeError("Rebind alone must never import or retire")
                recover("127.0.0.1", True, approval=merged_approval("127.0.0.1"))
                expected_rows = 1 + len(source.splitlines())
                if marker.exists() or journal.exists() or sql(src, "-c", counts) != f"{expected_rows}|2":
                    raise RuntimeError("Reconciled uncommitted journal failed to import exactly once")
            print("PASS: physical copy at the original TCP listener and under-bound v7 marker refused; scoped v8 import reconciled")
        # A first import has no pending marker yet. Use a witness from the live
        # original socket server; the offline copy has the same relation OIDs.
        journal = work / "lease-origin.txt"
        def origin_on_original():
            return sql(src, "-v", f"directory={src}", "-f", "-", input="""SELECT 'shares:unix-live:'||encode(sha256(convert_to((jsonb_build_array(
                :'directory'::text,current_setting('port'),current_database(),
                (SELECT oid::text FROM pg_database WHERE datname=current_database()),
                'public'::regnamespace::oid::text,'shares'::regclass::oid::text,'share_recovery_imports'::regclass::oid::text)
                || jsonb_build_array(extract(epoch FROM pg_postmaster_start_time())))::text,'UTF8')),'hex');""")
        with server(original, src), server(copy, dst):
            origin = origin_on_original()
            subprocess.run(["dotnet", host, "beam-journal-copy", src, dst, work / "pure-beam.txt"],
                           env=dict(app_env, MININGCORE_SOCKET_TEST_PORT=port), check=True, timeout=60)
            evidence = json.dumps(dict(poolId="test", miner="lease-first", ipAddress="", blockHeight=7,
                                       difficulty=1, networkDifficulty=1, created="2026-01-02T00:00:00Z",
                                       recoveryOriginLedger=origin)).encode() + b"\n"
            journal.write_bytes(evidence)
            before = sql(dst, "-c", counts)
            recover(dst, False)
            if journal.read_bytes() != evidence or sql(dst, "-c", counts) != before:
                raise RuntimeError("First import changed the copy or retired the source")
            recover(src, True)
            journal.write_bytes(evidence)
            recover(src, True)
            if sql(src, "-c", "SELECT count(*) FROM shares WHERE miner='lease-first'") != "1":
                raise RuntimeError("First import was not exactly once on the verified original")
            journal = work / "mixed-restart.txt"
            row = dict(json.loads(evidence), miner="before-restart", recoveryOriginLedger=origin)
            journal.write_text(json.dumps(row) + "\n")
            before_restart = merged_approval(src)
            winner = uuid4().hex
            reservation_hash = "e"*64
            created = "2026-01-02T00:00:00Z"
            sql(src, "-c", f"""INSERT INTO share_accounting_groups VALUES('{winner}',1,repeat('A',64),'{created}');
                INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created,accountingid,accountingrole,rewardbasissatoshis)
                VALUES('ltc-solo','reserved','',42,1,1,'{created}','{winner}',1,5000000000);
                INSERT INTO blocks(poolid,miner,status,type,blockheight,networkdifficulty,created,transactionconfirmationdata,hash,winningaccountingid,ordinaryrewardpolicy)
                VALUES('ltc-solo','reserved','pending','merged-parent-uncertain',42,1,'{created}',
                'merged-intake:parent-uncertain:{reservation_hash}:0','{reservation_hash}','{winner}','{policy("P")}')""")
        with server(original, src), server(copy, dst):
            new_origin = origin_on_original()
            if new_origin == origin:
                raise RuntimeError("The restarted PostgreSQL server did not produce a new witness")
            with journal.open("a") as out:
                print(json.dumps(dict(row, miner="after-restart", recoveryOriginLedger=new_origin)), file=out)
                print(json.dumps(dict(poolId="beam-journal", miner="beam-restart", difficulty=1,
                      networkDifficulty=1, blockHeight=8, ipAddress="", created=row["created"])), file=out)
            content = journal.read_bytes()
            check = """SELECT (SELECT count(*) FROM shares WHERE miner IN ('before-restart','after-restart','beam-restart')),
                (SELECT count(*) FROM share_recovery_imports WHERE filename='mixed-restart.txt')"""
            recover(dst, False)
            recover(src, False)
            if sql(dst, "-c", check) != "0|0" or sql(src, "-c", check) != "0|0" or journal.read_bytes() != content:
                raise RuntimeError("Mixed-origin refusal changed the evidence, shares or manifest")
            inspected = recover(src, True, "--rebind-recovery-ledger", "inspect")
            if origin not in inspected or new_origin not in inspected:
                raise RuntimeError("Inspection omitted a recorded server origin")
            token = re.search(r"confirmation=([A-F0-9]{64})", inspected)[1]
            recover(dst, False, "--rebind-recovery-ledger", token)
            recover(src, True, "--rebind-recovery-ledger", token)
            recover(dst, False)
            recover(src, True)
            if sql(src, "-c", check) != "3|1" or sql(dst, "-c", check) != "0|0":
                raise RuntimeError("Rebound mixed journal did not settle exclusively on its original ledger")
            journal.write_bytes(content)
            recover(src, False)
            recover(src, True, "--rebind-recovery-ledger", inspect(src))
            recover(src, True)
            if sql(src, "-c", check) != "3|1":
                raise RuntimeError("Replaying the reconciled journal duplicated credit")
            print("PASS: mixed Beam and two restart-era journal origins reconciled on the original exactly once")
            journal = work / "pps-side-outcome.txt"
            write_config(src)
            for args in (["--inspect-merged-ledger"], ["--inspect-merged-ledger", "-c", str(cfg), "-rs", str(journal)]):
                refused = subprocess.run(["dotnet", str(app), *args], cwd=root, capture_output=True, timeout=30)
                if refused.returncode == 0:
                    raise RuntimeError("Ledger inspection accepted missing or conflicting arguments")
            output = subprocess.check_output(["dotnet", str(app), "-c", str(cfg), "--inspect-merged-ledger"],
                                             cwd=root, text=True, timeout=30)
            approval, = re.findall(r"(?m)^[0-9a-f]{64}$", output)
            block = dict(poolId="doge-solo", miner="pps-finder", created="2026-01-02T00:00:00Z", blockHeight=8,
                         blockType="auxpow", blockHash="a"*64, isBlockCandidate=True, blockOnly=True,
                         networkDifficulty=1, transactionConfirmationData="coinbase")
            count = "SELECT count(*) FROM blocks WHERE miner='pps-finder'"
            for marked in (False, True):  # Ledger identity alone cannot identify old SOLO vs pooled outcomes.
                if marked:
                    block["requiresMergedLedger"] = True
                    block["ordinaryRewardPolicy"] = policy("A")
                content = (json.dumps(block) + "\n").encode()
                journal.write_bytes(content)
                recover(dst, False)
                if journal.read_bytes() != content or sql(dst, "-c", count) != "0":
                    raise RuntimeError("Missing approval allowed merged outcome import or retirement")
                recover(dst, False, approval=approval)
                if journal.read_bytes() != content or sql(dst, "-c", count) != "0":
                    raise RuntimeError("Wrong-ledger PPS outcome inserted or retired")
                recover(src, marked, approval=approval)
                if not marked:
                    if journal.read_bytes() != content or sql(src, "-c", count) != "0":
                        raise RuntimeError("Approved ledger consumed an unmarked outcome without entitlement")
                    continue
                if journal.exists() or sql(src, "-c", count) != "1":
                    raise RuntimeError("Approved PPS outcome was not recovered exactly once")
            print("PASS: -rs preserves unmarked legacy outcomes; marked pooled outcomes recover only on the approved ledger")
            journal = work / "sender-restart.txt"
            restart_block = dict(block, miner="merged-restart", blockHash="d"*64, blockHeight=41,
                                 requiresMergedLedger=True, recoveryOriginLedger="merged:"+before_restart)
            content = (json.dumps(restart_block)+"\n").encode()
            journal.write_bytes(content)
            recover(src, False, approval=approval)
            if journal.read_bytes() != content:
                raise RuntimeError("Restart refusal changed the sender journal")
            recover(src, True, "--rebind-recovery-ledger", inspect(src, approval), approval=approval)
            recover(src, True, approval=approval)
            if journal.exists() or sql(src, "-c", "SELECT count(*) FROM blocks WHERE miner='merged-restart'") != "1":
                raise RuntimeError("Reconciled sender journal did not recover exactly once")

            journal = work / "reserved-outcome.txt"
            outcome = dict(restart_block, poolId="ltc-solo", miner="reserved", created=created, blockHeight=42,
                           blockType="merged-parent", blockHash=reservation_hash, winningAccountingId=winner,
                           ordinaryRewardPolicy=policy("P"),
                           transactionConfirmationData="f"*64)
            markers = work / "state" / "share-recovery-import"
            def marker_state():
                return {p.name: p.read_bytes() for p in markers.glob("*") if p.is_file()}
            for stamp in ("merged:"+before_restart, origin):  # Split sender or local lease owner.
                local_owner = stamp == origin
                journal = work / ("owner-absent.txt" if local_owner else "reserved-outcome.txt")
                journal.write_text(json.dumps(dict(outcome, blockHeight=43, recoveryOriginLedger=stamp))+"\n")
                absent = journal.read_bytes()
                if local_owner:
                    recover(src, False, approval=approval)  # Normal owner-stamped import creates its pending marker first.
                prior = marker_state()
                diagnostic = recover(src, False, "--rebind-recovery-ledger", "inspect", approval=approval)
                if ("confirmation=" in diagnostic or
                    marker_state()!=prior or journal.read_bytes()!=absent or
                    sql(src,"-c",f"SELECT count(*) FROM share_recovery_imports WHERE filename='{journal.name}'")!="0"):
                    raise RuntimeError("Missing reservation produced a rebind or changed the evidence")
                if local_owner:
                    journal = work / "owner-present.txt"
                journal.write_text(json.dumps(dict(outcome, recoveryOriginLedger=stamp))+"\n")
                if local_owner:
                    recover(src, False, approval=approval)
                prior = marker_state()
                inspect(src, approval)  # Same stamp, same evidence, except the reserved height now exists.
                if marker_state()!=prior:
                    raise RuntimeError("Positive-control inspection wrote a recovery marker")
            journal = work / "reserved-outcome.txt"
            prior = marker_state()
            journal.write_text(json.dumps(dict(outcome, miner="other"))+"\n")
            recover(src, False, "--rebind-recovery-ledger", "inspect", approval=approval)
            journal.write_text(json.dumps(outcome)+"\n")
            content = journal.read_bytes()
            token = inspect(src, approval)
            recover(src, False, "--rebind-recovery-ledger", "0"*64, approval=approval)
            if marker_state() != prior or journal.read_bytes() != content or inspect(src, approval) != token:
                raise RuntimeError("Read-only inspection or refused token changed the import state")
            recover(src, True, "--rebind-recovery-ledger", token, approval=approval)
            recover(src, True, approval=approval)
            if sql(src, "-c", f"""SELECT (SELECT count(*) FROM shares WHERE accountingid='{winner}'),
                (SELECT count(*) FROM blocks WHERE blockheight=42 AND type='merged-parent' AND winningaccountingid='{winner}'),
                (SELECT count(*) FROM share_recovery_imports WHERE filename='reserved-outcome.txt')""") != "1|1|1":
                raise RuntimeError("Recovered outcome did not advance just its original reservation")

            journal = work / "legacy-paired-pps.txt"
            aid = uuid4().hex
            parent = dict(poolId="ltc-solo", miner="ltc-miner", worker="rig-1", userAgent="miner/1.0",
                          ipAddress="192.0.2.1", source="direct", sessionId="session-1",
                          created=datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"), difficulty=16, actualDifficulty=18,
                          shareDifficulty=16, networkDifficulty=100, blockHeight=200, rewardBasisSatoshis=5000000000,
                          ppsCalculatedAmount=8, accountingId=aid, accountingRole=2)
            parent["pairedShare"] = dict(parent, poolId="doge-solo", miner="doge-miner", difficulty=2000,
                                         actualDifficulty=2250, networkDifficulty=10000, blockHeight=300,
                                         rewardBasisSatoshis=1000000000000000, ppsCalculatedAmount=2000000, accountingRole=3)
            content = (json.dumps(parent)+"\n").encode()
            def financial_state(sock):
                return tuple(sql(sock, "-c", f"SELECT coalesce(jsonb_agg(to_jsonb(r) ORDER BY to_jsonb(r))::text,'[]') FROM {table} r")
                             for table in ("shares", "share_accounting_groups", "pps_share_credits", "balances",
                                           "balance_changes", "pps_credit_remainders", "share_recovery_imports"))
            before = financial_state(dst)
            journal.write_bytes(content)
            for fingerprint in (None, approval):
                recover(dst, False, approval=fingerprint)
                if journal.read_bytes() != content or financial_state(dst) != before:
                    raise RuntimeError("Legacy PPS refusal changed the source or a financial table on the copy")
            for _ in range(2):
                journal.write_bytes(content)
                recover(src, True, approval=approval)
                check = f"""SELECT (SELECT count(*) FROM share_accounting_groups WHERE accountingid='{aid}'),
                    (SELECT count(*) FROM shares WHERE accountingid='{aid}'),
                    (SELECT count(*) FROM pps_share_credits WHERE accountingid='{aid}'),
                    (SELECT count(*) FROM balances WHERE (poolid,address,amount) IN
                     (('ltc-solo','ltc-miner',8),('doge-solo','doge-miner',2000000))),
                    (SELECT count(*) FROM balance_changes WHERE poolid IN ('ltc-solo','doge-solo'))"""
                if journal.exists() or sql(src, "-c", check) != "1|2|2|2|2":
                    raise RuntimeError("Original did not book exactly one legacy pair with its exact PPS amounts")
            print("PASS: legacy paired PPS recovery refuses copy, preserves evidence and restores both exact balances once")
            journal = work / "legacy-parent-only-pps.txt"
            single = dict(parent, miner="ltc-only", accountingRole=1, accountingId=uuid4().hex)
            del single["pairedShare"]
            content = (json.dumps(single)+"\n").encode()
            journal.write_bytes(content)
            for fingerprint in (None, approval):
                recover(dst, False, approval=fingerprint)
                if journal.read_bytes()!=content or financial_state(dst)!=before:
                    raise RuntimeError("Parent-only PPS refusal changed evidence or credited the copy")
            for _ in range(2):
                journal.write_bytes(content)
                recover(src, True, approval=approval)
                check = f"""SELECT (SELECT count(*) FROM shares WHERE accountingid='{single["accountingId"]}'),
                    (SELECT count(*) FROM pps_share_credits WHERE accountingid='{single["accountingId"]}'),
                    (SELECT amount FROM balances WHERE poolid='ltc-solo' AND address='ltc-only'),
                    (SELECT count(*) FROM balance_changes WHERE address='ltc-only')"""
                if journal.exists() or not re.fullmatch(r"1\|1\|8(?:\.0+)?\|1", sql(src,"-c",check)):
                    raise RuntimeError("Original did not book exactly one parent-only PPS share and balance")
            journal = work / "parent-only-round.txt"
            workshare = dict(single,poolId="prop-recovery",miner="prop-miner",accountingId=uuid4().hex)
            del workshare["ppsCalculatedAmount"]
            content = (json.dumps(workshare)+"\n").encode()
            journal.write_bytes(content)
            for fingerprint in (None,approval):
                recover(dst,False,approval=fingerprint)
                if journal.read_bytes()!=content or financial_state(dst)!=before:
                    raise RuntimeError("Unbound parent-only round work changed the copy or retired the source")
            for _ in range(2):
                journal.write_bytes(content)
                recover(src,True,approval=approval)
            if sql(src,"-c",f"SELECT count(*),sum(difficulty) FROM shares WHERE accountingid='{workshare['accountingId']}'")!="1|16":
                raise RuntimeError("Original did not recover exactly the parent miner's work")
            sql(src,"-c","""INSERT INTO shares(poolid,miner,ipaddress,blockheight,difficulty,networkdifficulty,created)
                VALUES('prop-recovery','second','',200,48,100,now())""")
            subprocess.run(["dotnet",host,"settle-recovered-prop",src],env=dict(app_env,MININGCORE_SOCKET_TEST_PORT=port),check=True,timeout=60)
            if sql(src,"-c","""SELECT count(*)=2 AND bool_and((address,amount) IN (('prop-miner',25),('second',75)))
                FROM balance_changes WHERE poolid='prop-recovery'""")!="t":
                raise RuntimeError("Recovered parent-only round did not pay the expected 25/75 split")
            # A SOLO-only deployment need not have the optional accounting tables.
            journal = work / "pearl-single.txt"
            pearl = dict(workshare, poolId="pearl-recovery", miner="pearl-miner", accountingId=uuid4().hex)
            for _ in range(2):
                journal.write_text(json.dumps(pearl)+"\n")
                recover(src,True)  # Known non-merged coin: no foreign approval required.
            if sql(src,"-c",f"SELECT count(*) FROM shares WHERE accountingid='{pearl['accountingId']}'")!="1":
                raise RuntimeError("Legacy Pearl Single receipt did not recover exactly once")
            journal = work / "solo-schema.txt"
            sql(src, "-c", "ALTER TABLE pps_share_credits RENAME TO parked_pps_share_credits")
            write_config(src)
            output = subprocess.check_output(["dotnet", str(app), "-c", str(cfg), "--inspect-merged-ledger"],
                                             cwd=root, text=True, timeout=30)
            solo_approval, = re.findall(r"(?m)^[0-9a-f]{64}$", output)
            if solo_approval == approval:
                raise RuntimeError("Block-only approval reused the original pooled approval")
            block.pop("requiresMergedLedger")
            block.pop("ordinaryRewardPolicy")
            block.update(miner="solo-finder", blockHash="c"*64, blockHeight=9)
            legacy = (json.dumps(block) + "\n").encode()
            journal.write_bytes(legacy)
            recover(src, False, approval=approval)
            recover(src, False, approval=solo_approval)
            if journal.read_bytes() != legacy or sql(src, "-c", "SELECT count(*) FROM blocks WHERE miner='solo-finder'") != "0":
                raise RuntimeError("SOLO-only schema inferred entitlement from an unmarked outcome")
            journal = work / "marked-solo.txt"  # Preserve the refused evidence.
            block.update(miner="new-solo-finder", blockHash="b"*64, blockHeight=10, soloMergedOutcome=True,
                         ordinaryRewardPolicy=policy("A", "SOLO"))
            journal.write_text(json.dumps(block) + "\n")
            recover(src, True)
            if journal.exists() or sql(src, "-c", "SELECT count(*) FROM blocks WHERE miner='new-solo-finder' AND mergedsoloentitlement") != "1":
                raise RuntimeError("Known SOLO/SOLO outcome required pooled approval")
    print("PASS: redirected socket, same-path copy, legacy socket markers and restart refused; original v6 retired once")
    print("PASS: witnessed Beam intake and API status; rerouted TCP selection and post-send debit refused")
    print("PASS: copied balances never reached the wallet; original payment and debit persisted only on the lease ledger")


def journal_record_tcp():
    base = {"poolId": "test", "miner": "tcp-miner", "ipAddress": "127.0.0.1",
            "blockHeight": 2, "difficulty": 1, "networkDifficulty": 1, "created": "2026-01-02T00:00:00Z"}
    # Multiple scan batches and a collision only in the tail. Exercise all
    # supported representations of absent identity as well as a real receipt.
    rows = [dict(base, miner=f"bulk-{n}") for n in range(1000)]
    rows.extend([dict(base, miner="null-id", accountingId=None), dict(base, miner="empty-id", accountingId=""),
                 dict(base, miner="identified", accountingId=secrets.token_hex(16), accountingRole=1,
                      sessionId="session", shareDifficulty=1, actualDifficulty=1, rewardBasisSatoshis=100000000,
                      created=datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")), base])
    return "".join(json.dumps(row) + "\n" for row in rows).encode()


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"]))
