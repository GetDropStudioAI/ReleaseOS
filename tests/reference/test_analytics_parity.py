#!/usr/bin/env python3
"""The metrics on Postgres (REOS-198, the analytics port): the Postgres run of tests/reference/seed_and_query.py.

seed_and_query.py seeds a history THROUGH THE SQLITE TRIGGERS and runs all 36 metrics; its figures are committed in fixtures/expected_metrics.json.
This runs seed_and_query.py (so the seeding is always what the current schema produces), moves the seeded history and its CAB scenario copy into Postgres
with tools/migrate_sqlite_to_pg.py (row counts and checksums verified, so the data on Postgres is the data SQLite computed from), runs db/analytics.pg.sql
(the generated Postgres form of db/analytics.sql) with the same parameters, and demands the same rows: same columns, same order, same figures
(floats within 1e-9, because a Postgres double is a SQLite REAL).

  M1..M15   the classic metrics of one workspace                       (expected["metrics"])
  M16..M24  the executive metrics, five grouping/fiscal-year cases       (expected["executive"])
  M29..M36  the gate analytics, two scope cases                          (expected["gates"])
  M25..M28  the CAB module's metrics on the twelve-change scenario copy  (expected["cab"])

Needs psycopg2 and REOS_PG_DSN (a Postgres 16 server; the run uses its own schemas an_base and an_cab and drops them at the end).
Exit: 0 every figure equal, 1 a difference, 2 Postgres could not be used.   Library: run() -> list of problems.
"""
import json, math, os, re, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..", "..")
sys.path.insert(0, os.path.join(ROOT, "tools"))
EXPECTED = os.path.join(HERE, "fixtures", "expected_metrics.json")
PG_ANALYTICS = os.path.join(ROOT, "db", "analytics.pg.sql")


def parse_pg():
    sql = open(PG_ANALYTICS, encoding="utf-8").read()
    blocks = re.split(r"\n-- (M\d+ .*)\n-- name: (\w+)\n", sql)
    return {blocks[i + 1]: blocks[i + 2].strip().rstrip(";") for i in range(1, len(blocks) - 1, 3)}


def run_sql(cur, sql, params):
    names = set(re.findall(r"@(\w+)", sql))
    q = sql.replace("%", "%%")
    q = re.sub(r"@(\w+)", r"%(\1)s", q)
    cur.execute(q, {k: v for k, v in params.items() if k in names})
    return [d[0] for d in cur.description], [[float(v) if hasattr(v, "as_tuple") else v for v in r] for r in cur.fetchall()]


def same(a, b):
    if a is None or b is None:
        return a is None and b is None
    if isinstance(a, (int, float)) and isinstance(b, (int, float)) and not isinstance(a, bool):
        return math.isclose(float(a), float(b), rel_tol=1e-9, abs_tol=1e-9)
    return a == b


def compare(label, got_cols, got_rows, want_cols, want_rows, problems):
    if got_cols != want_cols:
        problems.append(f"{label}: columns {got_cols} != {want_cols}")
        return
    if len(got_rows) != len(want_rows):
        problems.append(f"{label}: {len(got_rows)} rows on Postgres, {len(want_rows)} on SQLite")
        return
    for n, (g, w) in enumerate(zip(got_rows, want_rows)):
        if len(g) != len(w) or not all(same(a, b) for a, b in zip(g, w)):
            problems.append(f"{label}: row {n} differs: Postgres {g} / SQLite {w}")
            return


def run(dsn=None, log=print):
    tmp_empty = tempfile.mkdtemp()
    import migrate_sqlite_to_pg as m
    psycopg2, _ = m.connect(dsn or os.environ.get("REOS_PG_DSN") or m.DEFAULT_DSN)
    dsn = dsn or os.environ.get("REOS_PG_DSN") or m.DEFAULT_DSN
    expected = json.load(open(EXPECTED))
    stmts = parse_pg()
    problems, checked = [], 0
    with tempfile.TemporaryDirectory() as tmp:
        subprocess.run([sys.executable, os.path.join(HERE, "seed_and_query.py"), "--scenario-out", tmp], check=True, stdout=subprocess.DEVNULL)
        # the base is the COMMITTED fixture, not tmp/base.db: trigger-made rows get random ids on every seeding, and the executive figures name PIRs by id
        for path, schema in ((os.path.join(HERE, "fixtures", "seed.db"), "an_base"), (os.path.join(tmp, "cab.db"), "an_cab")):
            m.migrate(path, dsn, schema, replace=True, log=lambda *_: None)
    _, conn = m.connect(dsn)
    try:
        cur = conn.cursor()
        # SQLite orders text by bytes; the generated Postgres SQL orders by the database's collation. Parity of row ORDER therefore needs a binary-order database
        # (C / POSIX / C.UTF-8). Fail with the reason instead of reporting a phantom metric difference (seen on the CI service's default en_US.utf8).
        cur.execute("SELECT datcollate FROM pg_database WHERE datname = current_database()")
        coll = cur.fetchone()[0]
        if coll not in ("C", "POSIX", "C.UTF-8", "C.utf8"):
            raise SystemExit(f"test_analytics_parity needs a binary-collation database (initdb --locale=C); this one is {coll!r}, whose text order differs from SQLite's (Q-198c)")

        def at(schema):
            cur.execute(f'SET search_path TO "{schema}", public')

        def case(label, name, params, want, schema):
            nonlocal checked
            at(schema)
            try:
                cols, rows = run_sql(cur, stmts[name], params)
            except Exception as e:     # a statement Postgres rejects is a finding, not a crash
                conn.rollback()
                problems.append(f"{label} {name}: Postgres refused the statement: {str(e).strip().splitlines()[0]}")
                return
            checked += 1
            compare(f"{label} {name}", cols, rows, want["columns"], want["rows"], problems)

        p = expected["params"]
        base = {"from": p["from"], "to": p["to"], "now": p["now"], "ws": json.dumps([p["ws"]]), "type": None, "by": ",", "fy": 1, "localday": p["now"][:10], "pir_due": "{}"}
        for name, want in expected["metrics"].items():
            case("classic", name, base, want, "an_base")
        ex = expected["executive"]
        for c in ex["cases"]:
            params = {**base, "from": ex["params"]["from"], "to": ex["params"]["to"], "now": ex["params"]["now"], "localday": ex["params"]["localDay"],
                      "ws": json.dumps(c["workspaces"]), "by": "," + "".join(b + "," for b in c["groupBy"]) if c["groupBy"] else ",", "fy": c["fiscalYearStartMonth"],
                      "pir_due": json.dumps(ex["params"]["pirDue"], sort_keys=True)}
            for name, want in c["metrics"].items():
                case(f"executive[{c['name']}]", name, params, want, "an_base")
        gt = expected["gates"]
        for c in gt["cases"]:
            params = {**base, "from": gt["params"]["from"], "to": gt["params"]["to"], "now": gt["params"]["now"], "localday": gt["params"]["localDay"],
                      "ws": json.dumps(c["workspaces"]), "gate_bd": json.dumps(c["gateBusinessDays"], sort_keys=True)}
            for name, want in c["metrics"].items():
                case(f"gates[{c['name']}]", name, params, want, "an_base")
        cb = expected["cab"]
        params = {**base, "from": cb["params"]["from"], "to": cb["params"]["to"], "now": cb["params"]["now"], "ws": json.dumps(["default"])}
        for name, want in cb["metrics"].items():
            case("cab", name, params, want, "an_cab")
        # an EMPTY database: SQLite answers NULL where Postgres would raise 'division by zero' on a zero count, and a figure over nothing must read the same on both
        import sqlite3, gen_pg_analytics as ga
        empty = os.path.join(tmp_empty, "empty.db")
        lite = sqlite3.connect(empty)
        lite.executescript(open(os.path.join(ROOT, "db", "schema.sql"), encoding="utf-8").read())
        lite.commit()
        lite.close()
        m.migrate(empty, dsn, "an_empty", replace=True, log=lambda *_: None)
        lite = sqlite3.connect(empty)
        for title, name, lsql in ga.parse_and_expand(open(ga.ANALYTICS, encoding="utf-8").read()):
            ep = {**base, "by": ",workspace,quarter,", "fy": 10, "gate_bd": "{}"}
            q = lsql
            c = lite.execute(q, {k: v for k, v in ep.items() if ":" + k in q})
            case("empty database", name, ep, {"columns": [d[0] for d in c.description], "rows": [list(r) for r in c.fetchall()]}, "an_empty")
        lite.close()
        cur.execute("SET search_path TO public")
        for schema in ("an_base", "an_cab", "an_empty"):
            cur.execute(f'DROP SCHEMA IF EXISTS "{schema}" CASCADE')
            conn.commit()   # one schema per transaction: dropping 143 tables and 573 triggers takes many locks
    finally:
        conn.close()
    log(f"{checked} metric runs on Postgres compared with SQLite's figures: {len(problems)} difference(s)")
    return problems


def main():
    try:
        problems = run()
    except Exception as e:
        if type(e).__name__ in ("OperationalError", "ModuleNotFoundError", "Refused"):
            print(f"cannot run: {e}", file=sys.stderr)
            return 2
        raise
    for p in problems:
        print("DIFFERENCE:", p)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
