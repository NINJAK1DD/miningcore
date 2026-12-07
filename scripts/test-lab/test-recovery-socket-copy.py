#!/usr/bin/env python3
"""Exercise -rs with two private socket-only physical copies at the same port."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from contextlib import contextmanager


def main(app, pg):
    if os.geteuid() == 0:
        raise RuntimeError("Run as the ordinary lab user")
    root = Path(__file__).resolve().parents[2]
    with tempfile.TemporaryDirectory(prefix="mc-rs-", dir="/tmp") as tmp:
        work = Path(tmp)
        original, copy = work / "original", work / "copy"
        src, dst = work / "a", work / "b"
        src.mkdir()
        dst.mkdir()
        port = "5432"  # No TCP listeners. Socket paths are inside a private directory.
        journal = work / "input.txt"
        cfg = work / "config.json"
        subprocess.run([pg / "initdb", "-D", original, "-U", "postgres", "-A", "trust", "--no-locale"],
                       check=True, stdout=subprocess.DEVNULL)

        @contextmanager
        def server(data, sock):
            ctl = [pg / "pg_ctl", "-D", data, "-w"]
            subprocess.run([*ctl, "-l", data / "test.log", "-o", f"-c listen_addresses='' -p {port} -k {sock}",
                            "start"], check=True, stdout=subprocess.DEVNULL)
            try:
                yield
            finally:
                subprocess.run([*ctl, "-m", "fast", "stop"], check=True, stdout=subprocess.DEVNULL)

        def sql(sock, *args):
            return subprocess.check_output([pg / "psql", "-XAtq", "-v", "ON_ERROR_STOP=1",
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
            alias.unlink()
            alias.symlink_to(dst, target_is_directory=True)
            recover(alias, False)
            recover(dst, False)
            if marker.read_bytes() != saved or journal.read_bytes() != source or sql(dst, "-c", counts) != "0|0":
                raise RuntimeError("Copy changed the manifest, journal or pending state")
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
    print("PASS: pending socket journal refused physical copy; original retired one share and one manifest")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(os.environ["MININGCORE_TEST_POSTGRES_BIN"]))
