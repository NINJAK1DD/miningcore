"""Opt-in PROP deletion benchmark. Uses only local, pinned disposable containers."""
import json
import ast
from pathlib import Path
import re
import subprocess
import time


ROOT = Path(__file__).resolve().parents[2]
REPO = ROOT / "src/Miningcore/Persistence/Postgres/Repositories/ShareRepository.cs"
SQL = REPO.read_text().split('DeleteRewardPageSql = @"', 1)[1].split('";', 1)[0]
SQL = SQL.replace("@poolId", "'test'").replace("@relation", "$1").replace("@tuples", "$2")


def docker(*args, sql=None):
    return subprocess.check_output(["docker", *args], input=sql, text=True, timeout=600).strip()


def cursor_snapshot(cid, major, partitioned):
    """Keep the real FOR UPDATE cursor open across an independently committed, eligible insert."""
    client = ["exec", "-i", cid, "psql", "-XqAt", "-v", "ON_ERROR_STOP=1", "-U", "postgres"]
    source = REPO.read_text()
    order = ast.literal_eval(source.split("const string RewardOrder = ", 1)[1].split(";", 1)[0])
    height = source.split("HeightFilter(long? maxHeight)", 1)[1].split('"')[1]
    cursor = source.split("OpenPropRewardCursorAsync", 1)[1].split('$@"', 1)[1].split('",', 1)[0]
    cursor = (cursor.replace("{cursor:N}", "probe").replace("{RewardOrder}", order)
              .replace("{HeightFilter(maxHeight)}", height).replace("@poolId", "'test'")
              .replace("@through", "'2026-01-02'").replace("@maxHeight", "101"))
    partition = ("PARTITION BY LIST(poolid); CREATE TABLE child PARTITION OF shares FOR VALUES IN ('test');"
                 " CREATE TABLE other PARTITION OF shares DEFAULT" if partitioned else "")
    docker(*client, sql=f"""
        CREATE TABLE shares(poolid text,miner text,difficulty float8,networkdifficulty float8,
                            blockheight bigint,created timestamptz) {partition};
        INSERT INTO shares SELECT 'test','original',1,1,101,'2026-01-01' FROM generate_series(1,100002);
        INSERT INTO shares VALUES ('test','higher',1,1,102,'2026-01-01'),('other','unrelated',1,1,101,'2026-01-01');
    """)
    with subprocess.Popen(["docker", *client], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as db:
        def execute(statement):
            db.stdin.write(statement + ";\nSELECT 'done';\n")
            db.stdin.flush()
            for line in db.stdout:
                if line.strip() == "done":
                    return
                yield line.strip()
            raise RuntimeError("Cursor probe lost its backend")

        list(execute(f"BEGIN; SET LOCAL statement_timeout='30s'; {cursor}"))
        for expected in (100000, 2, 0):
            rows = list(execute("FETCH FORWARD 100000 FROM reward_probe"))
            if len(rows) != expected or any(row.split("|")[1] != "original" for row in rows):
                raise RuntimeError("Unexpected snapshot contents")
            if not rows:
                break
            relation = rows[0].split("|")[-2]
            locators = ",".join('"' + row.split("|")[-1] + '"' for row in rows)
            delete = SQL.replace("$1", relation).replace("$2", "'{" + locators + "}'")
            if list(execute(f"WITH removed AS ({delete} RETURNING 1) SELECT count(*) FROM removed")) != [str(expected)]:
                raise RuntimeError("Page deletion mismatch")
            if expected == 100000:
                docker(*client, sql="""SET statement_timeout='5s';
                    INSERT INTO shares VALUES ('test','late',1,1,101,'2025-12-31');""")
        list(execute("COMMIT"))
        db.stdin.close()
        if db.wait(timeout=30):
            raise RuntimeError("Cursor transaction failed")
    if docker(*client, sql="SELECT miner FROM shares ORDER BY miner") != "higher\nlate\nunrelated":
        raise RuntimeError("Eligible late insert or control rows lost")
    docker(*client, sql="DROP TABLE shares;")
    print(major, "partitioned" if partitioned else "plain", "cursor snapshot passed", flush=True)


def measure(cid, major, size, partitioned):
    client = ["exec", "-i", cid, "psql", "-XqAt", "-v", "ON_ERROR_STOP=1", "-U", "postgres"]
    partition = ("PARTITION BY LIST(poolid); CREATE TABLE child PARTITION OF shares FOR VALUES IN ('test')"
                 if partitioned else "")
    docker(*client, sql=f"""
        CREATE TABLE shares(poolid text, n int, miner text, created timestamptz) {partition};
        INSERT INTO shares SELECT 'test',i,'miner-'||(i%40),now() FROM generate_series(1,{size}) i;
        CREATE INDEX ON shares(poolid,n);
        ANALYZE shares;
    """)
    # Keep one transaction open across all pages. Independently time an INSERT
    # after the first page is locked, and ensure it survives the entire deletion.
    with subprocess.Popen(["docker", *client], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True) as db:
        start = time.monotonic()
        db.stdin.write("""BEGIN;
            CREATE FUNCTION pg_temp.consume(lo int) RETURNS json LANGUAGE plpgsql AS $$
            DECLARE locs text[]; rel bigint; plan json;
            BEGIN
              SELECT array_agg(loc), min(r) INTO locs,rel FROM
                (SELECT ctid::text loc, tableoid::bigint r FROM shares WHERE poolid='test'
                   AND n BETWEEN lo AND lo+99999 FOR UPDATE) page;
              EXECUTE $q$EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) """ + SQL + """$q$ INTO plan USING rel,locs;
              RETURN plan;
            END $$;
            SELECT 'locked' FROM shares WHERE n=1 AND poolid='test' FOR UPDATE;
        """)
        db.stdin.flush()
        if db.stdout.readline().strip() != "locked":
            raise RuntimeError("Lock barrier failed")
        latency = docker(*client, sql="""SET statement_timeout='5s';
            DO $$DECLARE started timestamptz:=clock_timestamp(); BEGIN
              INSERT INTO shares VALUES('test',0,'late',now());
              PERFORM set_config('probe.ms',(1000*extract(epoch FROM clock_timestamp()-started))::text,false);
            END $$; SELECT current_setting('probe.ms');""")
        db.stdin.write(f"SELECT pg_temp.consume(i)::jsonb FROM generate_series(1,{size},100000) i;\nCOMMIT;\n")
        db.stdin.close()
        plans = [json.loads(line)[0] for line in db.stdout]
        if db.wait() or len(plans) != size // 100000:
            raise RuntimeError("Incomplete benchmark")
        duration = round(time.monotonic() - start, 3)
    if docker(*client, sql="SELECT count(*),min(n) FROM shares;") != "1|0":
        raise RuntimeError("Wrong rows consumed")
    print(major, size, "partitioned" if partitioned else "plain", "seconds", duration,
          "insert_ms", latency, "delete_ms", round(sum(p["Execution Time"] for p in plans), 2),
          "buffers", sum(p["Plan"][k] for p in plans for k in ("Shared Hit Blocks", "Shared Read Blocks")),
          "temp_written", sum(p["Plan"]["Temp Written Blocks"] for p in plans),
          "tid_pages", sum('"Tid Scan"' in json.dumps(p) for p in plans), flush=True)
    if any('"Seq Scan"' in json.dumps(p) for p in plans):
        raise RuntimeError("Sequential scan in PROP deletion plan")
    docker(*client, sql="DROP TABLE shares;")


if __name__ == "__main__":
    pins = Path(__file__).with_name("test-operator-schema-matrix.sh").read_text()
    for version in range(15, 19):
        digest = re.search(rf"  {version}\) digest=([0-9a-f]{{64}}) ", pins)[1]
        container = docker("run", "--pull=never", "--network=none", "-d", "-e",
                           "POSTGRES_PASSWORD=disposable-local-only", f"postgres:{version}@sha256:{digest}")
        try:
            for attempt in range(60):
                if subprocess.call(["docker", "exec", container, "pg_isready", "-qh", "127.0.0.1"]) == 0:
                    break
                time.sleep(1)
            for partitioned in (False, True):
                cursor_snapshot(container, version, partitioned)
            for rows in (100000, 500000, 1000000, 5000000):
                for partitioned in (False, True):
                    measure(container, version, rows, partitioned)
        finally:
            docker("rm", "-fv", container)
