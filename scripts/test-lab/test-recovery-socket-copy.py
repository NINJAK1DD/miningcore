#!/usr/bin/env python3
"""Exercise -rs with two private socket-only physical copies at the same port."""
import base64
import json
import re
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from contextlib import contextmanager, ExitStack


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
            prefix = ["docker", "exec", cid]
        original, copy = work / "original", work / "copy"
        src, dst = work / "a", work / "b"
        src.mkdir()
        dst.mkdir()
        port = "5432"  # No TCP listeners. Socket paths are inside a private directory.
        journal = work / "input.txt"
        cfg = work / "config.json"
        subprocess.run([*prefix, pg / "initdb", "-D", original, "-U", "postgres", "-A", "trust", "--no-locale"],
                       check=True, stdout=subprocess.DEVNULL)

        @contextmanager
        def server(data, sock):
            ctl = [*prefix, pg / "pg_ctl", "-D", data, "-w"]
            subprocess.run([*ctl, "-l", data / "test.log", "-o", f"-c listen_addresses='' -p {port} -k {sock}",
                            "start"], check=True, stdout=subprocess.DEVNULL)
            try:
                yield
            finally:
                subprocess.run([*ctl, "-m", "fast", "stop"], check=True, stdout=subprocess.DEVNULL)

        def sql(sock, *args):
            return subprocess.check_output([*prefix, pg / "psql", "-XAtq", "-v", "ON_ERROR_STOP=1",
                                           "-h", sock, "-p", port, "-U", "postgres", "-d", "postgres",
                                           *args], text=True).strip()

        def recover(sock, success):
            cfg.write_text(json.dumps({"pools": [{"id": "test", "coin": "bitcoin"}],
                "shareRecoveryFile": str(work / "active.txt"), "shareRecoveryStateDirectory": str(work / "state"),
                "persistence": {"postgres": {"host": str(sock), "port": int(port), "database": "postgres",
                                            "user": "miningcore", "password": "disposable"}}}))
            p = subprocess.run(["dotnet", str(app), "-c", str(cfg), "-rs", str(journal)], cwd=root,
                               capture_output=True, text=True, timeout=60)
            if (p.returncode == 0) != success:
                raise RuntimeError(p.stdout + p.stderr)

        with server(original, src):
            sql(src, "-c", "CREATE ROLE miningcore LOGIN; GRANT CREATE ON SCHEMA public TO miningcore")
            sql(src, "-1", "-f", root / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")
            sql(src, "-c", "SET miningcore.wallet_control_app_role='miningcore'",
                "-f", root / "src/Miningcore/Persistence/Postgres/Scripts/add_wallet_payout_control.sql")
        # Clean physical copy, including all OIDs. Do not copy a running cluster.
        shutil.copytree(original, copy)
        with server(original, src), server(copy, dst):
            journal.write_text(json.dumps({"poolId": "test", "miner": "miner", "ipAddress": "127.0.0.1",
                                           "blockHeight": 1, "difficulty": 1, "networkDifficulty": 1,
                                           "created": "2026-01-01T00:00:00Z"}) + "\n")
            counts = "SELECT (SELECT count(*) FROM shares),(SELECT count(*) FROM share_recovery_imports)"
            sql(src, "-c", "ALTER TABLE shares ADD CONSTRAINT pause_import CHECK(false)")
            alias = work / "selected"
            alias.symlink_to(src, target_is_directory=True)
            recover(alias, False)
            if "pause_import" not in (original / "test.log").read_text():
                raise RuntimeError("Import did not reach the simulated transaction failure: " + (original / "test.log").read_text())
            marker, = [p for p in (work / "state").rglob("*") if p.is_file()
                       and p.read_bytes().startswith(b"miningcore-share-recovery-import-v5")]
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
                                          saved.split(b"ledger=")[1].strip().decode()], text=True, timeout=30).strip()
            if not re.fullmatch(r"[a-f0-9]{64}", v3):
                raise RuntimeError("Missing historical endpoint witness")
            if marker.read_bytes() != saved or journal.read_bytes() != source or sql(dst, "-c", counts) != "0|0":
                raise RuntimeError("Copy changed the manifest, journal or pending state")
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
            legacy = saved.split(b"ledger=")[0].replace(b"import-v5", b"import-v4") + b"ledger=" + old.encode() + b"\n"
            marker.write_bytes(legacy)
            for sock in (src, dst):
                recover(sock, False)
                if marker.read_bytes() != legacy or journal.read_bytes() != source or sql(sock, "-c", counts) != "0|0":
                    raise RuntimeError("Ambiguous v4 marker advanced")
            marker.write_bytes(saved)
            recover(src, True)
            archive, = work.glob("input.txt.imported-*")
            if (archive.read_bytes() != source or journal.exists() or marker.exists() or
                    sql(src, "-c", counts) != "1|1" or sql(dst, "-c", counts) != "0|0"):
                raise RuntimeError("Original did not retire exactly one committed import")

            # A v3 pending marker written with a parent component must reconcile on its
            # original endpoint, without replay or broadening a v4/v5 socket marker.
            journal.write_bytes(source)
            retired = work / "input.txt.imported-v3"
            v3marker = re.sub(rb"archivePathBase64=[^\n]+", b"archivePathBase64=" +
                              base64.b64encode(os.fsencode(retired)), saved.split(b"ledger=")[0])
            marker.parent.mkdir(parents=True, exist_ok=True)
            marker.write_bytes(v3marker.replace(b"import-v5", b"import-v3") + b"ledger=" + v3.encode() + b"\n")
            recover(src / ".." / src.name, True)
            if marker.exists() or journal.exists() or retired.read_bytes() != source or sql(src, "-c", counts) != "1|1":
                raise RuntimeError("Historical v3 resume replayed or failed retirement")
    print("PASS: redirected socket file refused; original v5 and legacy v3 retired exactly once")
    print("PASS: copied balances never reached the wallet; original payment and debit persisted only on the lease ledger")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"]))
