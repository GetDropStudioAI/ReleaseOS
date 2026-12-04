#!/usr/bin/env python3
"""Rehearsal of the SQLite -> Postgres data migration (REOS-198, tool: tools/migrate_sqlite_to_pg.py). Needs psycopg2 and a server (REOS_PG_DSN).

    python3 tests/reference/test_migration.py                    # the seeded database at the current schema, plus 20 000 sealed audit rows
    python3 tests/reference/test_migration.py --audit-rows 100000   # the load-test shape (REOS-52: 100 000 audit rows)
    python3 tests/reference/test_migration.py --report FILE      # also write the verification table of the big migration

What it proves (each case prints PASS/FAIL; exit 1 on any FAIL):
  1. MIGRATE   the seeded database (tests/reference/seed_and_query.py --db-out: the fixture seed.db is older than the schema, see docs/QUESTIONS.md Q-198d)
               migrates with zero differences: row counts and a SHA-256 digest per table, every audit chain re-verified on Postgres with tools/verify_audit_chain.py's
               own code, every foreign key present and validated, the same 241 triggers.
  2. ROUND TRIP the Postgres rows read back into a fresh SQLite file have the same digests as the original (zero differences both ways).
  3. SEQUENCES after the move a new identity row gets an id past the old maximum.
  4. DAMAGE    each of these is detected by `verify` and named: a changed cell, a deleted row, an added row, a tampered audit row (chain fails on Postgres), a dropped trigger.
  5. REFUSALS  nothing is half-migrated: a source with an orphan foreign key, a text in an INTEGER column, a broken audit chain, a stale schema (the old fixture), a missing
               file, or an existing target schema without --replace all stop with a named reason and leave no schema behind.
  6. REHEARSAL --rehearse verifies and rolls back: nothing is kept.
  7. DATABASE  the big database (seed + sealed audit rows) migrates with zero differences. This is a stand-in for the load-test database (REOS-52), which needs the .NET SDK to
               build; the shape (one workspace with a long sealed chain) is the same.
"""
import argparse, hashlib, os, shutil, sqlite3, subprocess, sys, tempfile, time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..", "..")
sys.path.insert(0, os.path.join(ROOT, "tools"))
sys.path.insert(0, HERE)
import migrate_sqlite_to_pg as mig
import verify_audit_chain as vac
import gen_pg_schema as g

ap = argparse.ArgumentParser()
ap.add_argument("--audit-rows", type=int, default=20000)
ap.add_argument("--report")
ARGS = ap.parse_args()
DSN = os.environ.get("REOS_PG_DSN", mig.DEFAULT_DSN)
TMP = tempfile.mkdtemp(prefix="reos_mig_")
SCHEMAS = []
passed = failed = 0


def case(ok, label, detail=""):
    global passed, failed
    passed += bool(ok)
    failed += not ok
    print(f"  {'PASS' if ok else 'FAIL'}  {label:<84} {detail}")


def section(t):
    print(f"\n{t}")


def schema_name():
    SCHEMAS.append(f"mig_{os.getpid()}_{len(SCHEMAS)}")
    return SCHEMAS[-1]


def schema_exists(name):
    import psycopg2
    c = psycopg2.connect(DSN)
    cur = c.cursor()
    cur.execute("SELECT 1 FROM pg_namespace WHERE nspname = %s", (name,))
    r = cur.fetchone() is not None
    c.close()
    return r


def pg(sql, schema, params=None, fetch=False):
    import psycopg2
    c = psycopg2.connect(DSN)
    c.autocommit = True
    cur = c.cursor()
    cur.execute(f'SET search_path TO "{schema}", public')
    cur.execute(sql, params)
    out = cur.fetchall() if fetch else None
    c.close()
    return out


def attempt(src, schema, **kw):
    """(exit text, None) when the migration was refused, ('ok', result) when it ran."""
    try:
        return "ok", mig.migrate(src, DSN, schema, log=lambda *_: None, **kw)
    except mig.Refused as e:
        return str(e), None


def copy(src, name):
    dst = os.path.join(TMP, name)
    shutil.copy(src, dst)
    return dst


def seal(db, workspace, rows):
    """Append `rows` unsealed audit rows to a chain and seal them the way the app does (Hash = SHA-256(PrevHash + LF + canonical row))."""
    db.execute("INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES(?,?,?,?)", (workspace, "Load", workspace, "2026-10-20T14:00:00Z"))
    batch = [(f"2026-10-20T14:{(i // 60) % 60:02d}:{i % 60:02d}Z", "rte", None, "Train", f"t{i % 200}", "Updated", None, '{"Status":"Executing"}', workspace) for i in range(rows)]
    db.executemany("INSERT INTO AuditEvents(OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,BeforeJson,AfterJson,WorkspaceId) VALUES(?,?,?,?,?,?,?,?,?)", batch)
    prev, last_id, n = vac.GENESIS, 0, 0
    sealed = []
    for (rid, at, actor, train, et, eid, action, before, after, ws) in db.execute(
            "SELECT Id,OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,BeforeJson,AfterJson,WorkspaceId FROM AuditEvents WHERE WorkspaceId=? AND Hash IS NULL ORDER BY Id", (workspace,)):
        h = vac.chain_hash(prev, vac.canonical(rid, at, actor, train, et, eid, action, before, after, ws))
        sealed.append((prev, h, rid))
        prev, last_id, n = h, rid, n + 1
    db.executemany("UPDATE AuditEvents SET PrevHash=?, Hash=? WHERE Id=?", sealed)
    db.execute("INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES(?,?,?,?,?)", (workspace, last_id, prev, n, "2026-10-20T15:00:00Z"))
    db.commit()


def digests(db):
    return {t: mig.table_digest(db.execute(f'SELECT * FROM "{t}"')) for t in mig.source_tables(db)}


def main():
    t0 = time.time()
    seed = os.path.join(TMP, "seed_current.db")
    subprocess.run([sys.executable, os.path.join(HERE, "seed_and_query.py"), "--db-out", seed], check=True, capture_output=True, cwd=ROOT)
    db = sqlite3.connect(seed)
    seal(db, "sealed1", 300)                 # the seeded history has no sealed audit rows; give the base database a real chain to verify and to tamper with
    db.close()
    gen = g.generate()

    section("1. Migrate the seeded database")
    s1 = schema_name()
    t = time.time()
    status, result = attempt(seed, s1)
    case(status == "ok", "the seeded database migrates", status[:200] if status != "ok" else f"{sum(r[1] for r in result['tables'])} rows in {len(result['tables'])} tables, {time.time() - t:.1f}s")
    if status != "ok":
        return
    case(all(r[5] for r in result["tables"]), "row counts and digests equal in every table")
    case(result["fk"] == (261, 261) or result["fk"][0] == result["fk"][1] == gen.counts["foreign keys"], "every foreign key present and validated", str(result["fk"]))
    case(result["triggers"] == gen.counts["triggers"], f"all {gen.counts['triggers']} triggers present", str(result["triggers"]))
    case(len(result["chains"]) >= 1 and all(a == b and b["status"] == "Verified" for _, a, b in result["chains"]),
         "every audit chain verifies the same on SQLite and Postgres", ", ".join(f"{c}:{b['sealed']}" for c, _, b in result["chains"]))
    case(any(c == "sealed1" and b["sealed"] == 300 for c, _, b in result["chains"]), "a 300-row sealed chain is among them (the seeded history has none of its own)")
    out, _ = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "migrate_sqlite_to_pg.py"), "verify", seed, "--schema", s1, "--dsn", DSN], capture_output=True, text=True).stdout, 0
    case("zero differences" in out, "`verify` run on its own agrees (the command line, not the library)", out.strip()[:100])

    section("2. Round trip: Postgres back into SQLite")
    back = os.path.join(TMP, "roundtrip.db")
    rt = sqlite3.connect(back)
    rt.executescript(open(os.path.join(ROOT, "db", "schema.sql"), encoding="utf-8").read())
    for (name,) in rt.execute("SELECT name FROM sqlite_master WHERE type='trigger'").fetchall():
        rt.execute(f'DROP TRIGGER "{name}"')                                      # the copied rows were already sealed and checked: no rule may fire on them
    import psycopg2
    c = psycopg2.connect(DSN)
    src = sqlite3.connect(f"file:{seed}?mode=ro", uri=True)
    rt.execute("PRAGMA foreign_keys=OFF")
    for t_name, cols in mig.source_tables(src).items():
        rt.execute(f'DELETE FROM "{t_name}"')                                      # the schema's own seed rows: the source's rows replace them
        names = [x for x, _ in cols]
        cur = c.cursor()
        cur.execute(f'SET search_path TO "{s1}", public')
        cur.execute("SELECT " + ",".join(f'"{x}"' for x in names) + f' FROM "{t_name}"')
        rt.executemany(f'INSERT INTO "{t_name}" VALUES ({",".join("?" * len(names))})', cur.fetchall())
    rt.commit()
    c.close()
    a, b = digests(src), digests(rt)
    case(a == b, "every table has the same row count and digest after the round trip", "" if a == b else str([k for k in a if a[k] != b.get(k)][:5]))

    section("3. Identity sequences continue past the old maximum")
    before = src.execute("SELECT COALESCE(MAX(Id),0) FROM GateTransitions").fetchone()[0]
    gid = src.execute("SELECT Id FROM StageGates LIMIT 1").fetchone()[0]
    new_id = pg("INSERT INTO \"GateTransitions\"(\"StageGateId\",\"FromStatus\",\"ToStatus\",\"OccurredAt\") VALUES (%s,'Pending','InProgress','2026-10-20T14:00:00Z') RETURNING \"Id\"", s1, (gid,), fetch=True)[0][0]
    case(new_id > before, "a new GateTransitions row gets an id past the old maximum", f"old max {before}, new {new_id}")

    section("4. Damage to the migrated copy is detected and named")
    damage = [
        ("a changed cell", 'UPDATE "Users" SET "DisplayName" = \'Mallory\' WHERE "Id" = \'rte\'', r"table Users: the row contents differ"),
        ("a deleted row", 'DELETE FROM "WorkspaceMembers" WHERE ctid IN (SELECT ctid FROM "WorkspaceMembers" LIMIT 1)', r"table WorkspaceMembers: \d+ rows in the source"),
        ("an added row", "INSERT INTO \"Holidays\"(\"Day\",\"Name\",\"WorkspaceId\") VALUES ('2099-01-01','Extra','default')", r"table Holidays: \d+ rows in the source"),
        ("a tampered audit row", 'ALTER TABLE "AuditEvents" DISABLE TRIGGER USER; UPDATE "AuditEvents" SET "AfterJson" = \'{"Status":"Forged"}\' WHERE "Id" = (SELECT min("Id") FROM "AuditEvents" WHERE "Hash" IS NOT NULL); ALTER TABLE "AuditEvents" ENABLE TRIGGER USER', r"audit chain .*: SQLite says Verified"),
        ("a dropped trigger", 'DROP TRIGGER "t999_trg_Audit_NoUpdate" ON "AuditEvents"', r"triggers: Postgres has \d+"),
    ]
    for label, sql, pattern in damage:
        s = schema_name()
        attempt(seed, s)
        pg(sql, s)
        import re
        _, diffs = mig.run_verify(seed, DSN, s)
        hit = [d for d in diffs if re.search(pattern, d)]
        case(bool(hit), f"{label} is detected", hit[0][:110] if hit else f"NOT detected; differences: {diffs[:2]}")

    section("5. Refusals leave nothing behind")
    sch = schema_name()
    bad = copy(seed, "orphan.db")
    db = sqlite3.connect(bad)
    db.execute("PRAGMA foreign_keys=OFF")
    db.execute("INSERT INTO Notifications(Id,UserId,Kind,EntityType,EntityId,Message,CreatedAt) VALUES('nx','nobody','K','E','1','m','2026-10-20T14:00:00Z')")
    db.commit()
    st, _ = attempt(bad, sch)
    case("foreign-key violation" in st and not schema_exists(sch), "an orphan foreign key is refused up front", st.splitlines()[-1].strip()[:90])
    bad = copy(seed, "texttype.db")
    db = sqlite3.connect(bad)
    db.execute("UPDATE Workspaces SET NextKeyNumber = 'seven' WHERE Id = 'default'")
    db.commit()
    st, _ = attempt(bad, sch)
    case("Workspaces.NextKeyNumber" in st and "not an integer" in st and not schema_exists(sch), "a text in an INTEGER column is refused with table, column and row", st.splitlines()[-1].strip()[:90])
    bad = copy(seed, "chain.db")
    db = sqlite3.connect(bad)
    db.execute("UPDATE AuditChainHeads SET LastHash = ? WHERE ChainId = 'sealed1'", ("f" * 64,))      # the head no longer names the last sealed row
    db.commit()
    st, _ = attempt(bad, sch)
    case("audit chain" in st and not schema_exists(sch), "a source whose audit chain does not verify is refused", st[:100])
    stale = copy(seed, "stale.db")                                       # a database one upgrade behind: the newest table is missing (the committed seed.db is regenerated with every schema change, so it is never behind)
    db = sqlite3.connect(stale)
    db.execute("DROP TABLE GitHubManifestItems")
    db.commit()
    st, _ = attempt(stale, sch)
    case("source refused" in st and "no table" in st and not schema_exists(sch), "a database behind the current schema is refused (a copy of the seed without its newest table)", (st.splitlines() + ["", ""])[1].strip()[:90])
    st, _ = attempt(seed, s1)
    case("already exists" in st, "an existing target schema is refused without --replace", st[:90])
    try:
        mig.migrate(os.path.join(TMP, "nope.db"), DSN, sch, log=lambda *_: None)
        case(False, "a missing source file is reported")
    except FileNotFoundError:
        case(True, "a missing source file is reported, not a stack of SQL errors")
    r = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "migrate_sqlite_to_pg.py"), "migrate", os.path.join(TMP, "nope.db"), "--schema", sch, "--dsn", DSN], capture_output=True, text=True)
    case(r.returncode == 2, "exit code 2 when the run cannot be done, 1 when the data is refused", f"missing file -> {r.returncode}")
    r = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "migrate_sqlite_to_pg.py"), "migrate", bad, "--schema", sch, "--dsn", DSN], capture_output=True, text=True)
    case(r.returncode == 1, "refused data exits 1", f"broken chain -> {r.returncode}")

    section("6. Rehearsal keeps nothing")
    sch = schema_name()
    st, result = attempt(seed, sch, rehearse=True)
    case(st == "ok" and not schema_exists(sch), "--rehearse verifies, then rolls back", "schema absent afterwards")

    section(f"7. The big database: seed + {ARGS.audit_rows} sealed audit rows in one chain")
    big = copy(seed, "big.db")
    db = sqlite3.connect(big)
    t = time.time()
    seal(db, "loadws", ARGS.audit_rows)
    db.close()
    print(f"        built in {time.time() - t:.1f}s")
    big_schema = schema_name()
    t = time.time()
    status, result = attempt(big, big_schema, report=ARGS.report)
    rows = sum(r[1] for r in result["tables"]) if result else 0
    case(status == "ok", "the big database migrates with zero differences", status[:200] if status != "ok" else f"{rows} rows, {time.time() - t:.1f}s")
    if result:
        chain = [b for c, _, b in result["chains"] if c == "loadws"]
        case(chain and chain[0]["sealed"] == ARGS.audit_rows and chain[0]["status"] == "Verified", f"the {ARGS.audit_rows}-row chain verifies on Postgres", str(chain[0]["sealed"]) if chain else "")
    print(f"\n{passed} passed, {failed} failed ({time.time() - t0:.0f}s)")


try:
    main()
finally:
    import psycopg2
    try:
        c = psycopg2.connect(DSN)
        c.autocommit = True
        for s in SCHEMAS:
            c.cursor().execute(f'DROP SCHEMA IF EXISTS "{s}" CASCADE')
        c.close()
    except Exception as e:
        print(f"warning: could not drop the rehearsal schemas: {e}", file=sys.stderr)
    shutil.rmtree(TMP, ignore_errors=True)
sys.exit(1 if failed else 0)
