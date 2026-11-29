"""Same-event trigger order, proven on Postgres against SQLite (REOS-197, plan docs/proposals/postgres-port-plan.md section 3).

SQLite fires same-event triggers newest-first; Postgres fires them in trigger-name order. tools/gen_pg_schema.py names every
trigger t{1000-file_order}_{name} so the two orders agree (option A, PG-4). The schema oracle (test_schema.py) pins the order
only where one case happens to break two rules; this file proves it deliberately:

  1. manifest    every same-event group in db/schema.sql: Postgres name order == SQLite newest-first order (all groups, not only batch 1)
  2. pairs       batch-1 statements that break SEVERAL rules at once: SQLite is the specification, the winning message is pinned here
                 and Postgres must report the same one (trains, gates, Compliance separation of duties)
  3. cascades    the AFTER group on StageGates writes its audit rows in the same order on both engines (the audit Id order is the hash-chain order)

    python3 tests/reference/test_trigger_order.py                 # SQLite specification vs Postgres (needs psycopg2 and REOS_PG_DSN)
    python3 tests/reference/test_trigger_order.py --sqlite-only   # only checks the pinned winners against SQLite (no server needed)

Exit: 0 all pass, 1 a case failed, 2 Postgres could not be used.
"""
import ast, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "..", "tools"))
import dialect

SQLITE_ONLY = "--sqlite-only" in sys.argv
ORACLE = os.path.join(HERE, "test_schema.py")

# Reuse the oracle's own fixture (db_fresh and its helpers) so this file cannot drift from it: pull the definitions out of the flat script.
ns = {"__file__": ORACLE, "os": os}
for node in ast.parse(open(ORACLE, encoding="utf-8").read()).body:
    if (isinstance(node, ast.Assign) and getattr(node.targets[0], "id", "") in ("NOW", "SCHEMA")) or \
       (isinstance(node, ast.FunctionDef) and node.name in ("db_fresh", "done_task", "start", "certify")):
        exec(compile(ast.Module([node], []), ORACLE, "exec"), ns)
NOW, SCHEMA = ns["NOW"], ns["SCHEMA"]

BACKENDS = {"sqlite": dialect.backend("sqlite")}
if not SQLITE_ONLY:
    try:
        BACKENDS["postgres"] = dialect.backend("postgres")
    except ModuleNotFoundError as e:
        print(f"cannot run against Postgres: {e}. Install tests/reference/requirements-postgres.txt or pass --sqlite-only", file=sys.stderr)
        sys.exit(2)

passed = failed = 0


def report(ok, label, detail=""):
    global passed, failed
    passed += bool(ok)
    failed += not ok
    print(f"  {'PASS' if ok else 'FAIL'}  {label:<78} {detail}")


def fresh(engine):
    ns["DIALECT"] = BACKENDS[engine]
    return ns["db_fresh"]()


def outcome(engine, db, sql):
    be = BACKENDS[engine]
    try:
        db.execute(sql)
        return "allowed"
    except be.blocked_errors as e:
        return f"blocked: {e}"
    except be.other_errors as e:
        return f"error: {e}"


# ------------------------------------------------------------------------------------------------------------------ 1. manifest
print("\n1. Manifest: Postgres name order equals SQLite newest-first order, every same-event group")
if "postgres" in BACKENDS:
    import schema_inventory as inv
    _, _, _, groups = inv.build()
    db = fresh("postgres")
    cur = db.conn.cursor()
    cur.execute("""SELECT c.relname, t.tgname, t.tgtype FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid
                   WHERE NOT t.tgisinternal AND c.relnamespace = current_schema()::regnamespace""")
    pg_groups = {}
    for table, tgname, tgtype in cur.fetchall():
        timing = "BEFORE" if tgtype & 2 else ("INSTEAD OF" if tgtype & 64 else "AFTER")
        for bit, ev in ((4, "INSERT"), (8, "DELETE"), (16, "UPDATE")):
            if tgtype & bit:
                pg_groups.setdefault((table, timing, ev), []).append(tgname)
    bad, multi = [], 0
    for key, g in sorted(groups.items()):
        if len(g) < 2:
            continue
        multi += 1
        want = [t["name"] for t in inv.sqlite_order(g)]
        got = [re.sub(r"^t\d+_", "", n) for n in sorted(pg_groups.get(key, []), key=lambda n: n.encode())]
        if got != want:
            bad.append((key, want, got))
    report(not bad, f"{multi} groups with more than one trigger fire in the same order", f"{len(bad)} differ" if bad else "")
    for key, want, got in bad:
        print(f"      {key}\n        SQLite   {want}\n        Postgres {got}")
    expected = sum(len(g) for g in groups.values())
    report(sum(len(v) for v in pg_groups.values()) >= expected, "every source trigger exists on Postgres under its numbered name",
           f"{expected} source triggers")
else:
    print("  (skipped: --sqlite-only)")

# --------------------------------------------------------------------------------------------------------------------- 2. pairs
# (label, setup statements, violating statement, the message that must win). Winners were read off SQLite, never guessed:
# the rule that is NEWEST in db/schema.sql wins among those the statement breaks.
GATE_CERT = lambda gid, who: ns["certify"](gid, who)
TRAIN_UPDATE = "UPDATE ReleaseTrains SET {} WHERE Id='t1'"
TYPE_SETUP = ["INSERT INTO ReleaseTypes(Id,Name) VALUES('ty1','CERT')", "UPDATE ReleaseTrains SET ReleaseTypeId='ty1' WHERE Id='t1'"]
W2_SETUP = [f"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','W2','w2','{NOW}')"]
# a Gated train with no baseline (the freeze gate is renamed so certifying it captures none), no Go decision
GATED = ["UPDATE StageGates SET GateName='Build Verify' WHERE Id='g1'", "__done_task__:k1:rte", "UPDATE StageGates SET Status='InProgress',LastChangedByUserId='rte' WHERE Id='g1'",
         ns["certify"]("g1", "rte"), "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'"]
PAIRS = [
    # ReleaseTrains BEFORE UPDATE (9 triggers, 24 of 36 pairs inverted without the numbering)
    ("train: illegal move + losing the release type (the plan's worked example)", TYPE_SETUP,
     TRAIN_UPDATE.format("CurrentStatus='Complete',CloseCode='Successful',ReleaseTypeId=NULL"), "A release cannot lose its release type"),
    ("train: illegal move + changing the release key", [],
     TRAIN_UPDATE.format("CurrentStatus='Complete',CloseCode='Successful',ReleaseKey='X-1'"), "A release key never changes"),
    ("train: illegal move + moving workspace", W2_SETUP,
     TRAIN_UPDATE.format("CurrentStatus='Complete',CloseCode='Successful',WorkspaceId='w2'"), "A row cannot move to another workspace"),
    ("train: Gated to Executing, High risk, no Go, no baseline, no rollback (rollback rule is the newest of four)", GATED,
     TRAIN_UPDATE.format("CurrentStatus='Executing'"), "High-risk train requires a rehearsed rollback"),
    ("train: Gated to Executing, Low risk, no Go, no baseline (baseline rule next)", ["UPDATE ReleaseTrains SET RiskTier='Low' WHERE Id='t1'"] + GATED,
     TRAIN_UPDATE.format("CurrentStatus='Executing'"), "Executing requires a captured baseline"),
    # StageGates BEFORE UPDATE (10 triggers, 24 of 45 pairs inverted without the numbering)
    ("gate: Compliance certified by a non-Governance user, earlier gate open, open tasks", [],
     GATE_CERT("g2", "dev"), "Compliance gates are certified by Governance Officers only"),
    ("gate: Governance certifier, earlier gate not certified, open tasks", [],
     GATE_CERT("g2", "gov1"), "An earlier gate is not certified"),
    ("gate: Governance certifier completed a task in the gate AND earlier gate not certified",
     ["__done_task__:k2:gov1"], GATE_CERT("g2", "gov1"), "Segregation of duties: certifier completed a task in this gate"),
    ("gate: Standard gate Pending to Certified (illegal move + open tasks)", [],
     GATE_CERT("g1", "rte"), "Gate has open checklist tasks"),
]
print("\n2. Pairs: a statement that breaks several rules reports the winner SQLite reports (batch 1: trains, gates, Compliance SoD)")


def prepare(engine, db, setup):
    for s in setup:
        if s.startswith("__done_task__:"):
            _, task, who = s.split(":")
            ns["done_task"](db, task, who)
        else:
            db.execute(s)


for label, setup, stmt, winner in PAIRS:
    results = {}
    for engine in BACKENDS:
        db = fresh(engine)
        prepare(engine, db, setup)
        results[engine] = outcome(engine, db, stmt)
    spec = results["sqlite"]
    pinned = spec.startswith("blocked") and winner in spec
    same = all(r == spec for r in results.values())
    report(pinned and same, label, "" if pinned and same else f"pinned={winner!r} " + " | ".join(f"{e}: {r[:70]}" for e, r in results.items()))

# ------------------------------------------------------------------------------------------------------------------- 3. cascades
print("\n3. Cascades: StageGates AFTER UPDATE (evidence lock, transition log, baseline capture) write rows in the same order")


def cascade_rows(engine):
    db = fresh(engine)
    ns["done_task"](db, "k1", "rte")
    ns["start"](db, "g1", "rte")
    db.execute(ns["certify"]("g1", "rm"))
    audit = [tuple(r) for r in db.execute("SELECT EntityType, Action, ActorUserId, OccurredAt FROM AuditEvents ORDER BY Id").fetchall()]
    # a time the service wrote (LastChangedAt) must match exactly; one that fell back to the database clock (the start() helper sets none) is only marked
    gates = [(f, t, a, at if at.startswith("2026-10-") else "database clock") for f, t, a, at in
             (tuple(r) for r in db.execute("SELECT FromStatus, ToStatus, ActorUserId, OccurredAt FROM GateTransitions ORDER BY Id").fetchall())]
    return audit, gates


try:
    spec_audit, spec_gates = cascade_rows("sqlite")
    actions = [a[1] for a in spec_audit]
    report(actions == ["EvidenceLocked", "AutoCaptured"] and spec_gates,
           "SQLite: certifying Code Freeze audits EvidenceLocked then AutoCaptured (newest rule first) and logs the transition", str(actions))
    for engine in BACKENDS:
        if engine == "sqlite":
            continue
        audit, gates = cascade_rows(engine)
        report(audit == spec_audit, f"{engine}: audit rows (entity, action, actor, time) in the same Id order", "" if audit == spec_audit else f"\n      SQLite  {spec_audit}\n      {engine} {audit}")
        report(gates == spec_gates, f"{engine}: gate transition rows identical", "" if gates == spec_gates else f"{spec_gates} vs {gates}")
except Exception as e:           # never silent: the cascade fixture failing is a result, not a skip
    report(False, "cascade comparison ran", f"{type(e).__name__}: {e}")

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
