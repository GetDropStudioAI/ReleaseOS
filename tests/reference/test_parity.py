#!/usr/bin/env python3
"""SQLite / Postgres rule parity (REOS-198). Proves that the Postgres port carries the SAME rules as the SQLite contract, and says which oracle case proves each.

    python3 tests/reference/test_parity.py                 # needs psycopg2 and a server (REOS_PG_DSN); exit 0 only when there is no drift
    python3 tests/reference/test_parity.py --write         # also (re)write docs/proposals/postgres-parity-table.md
    python3 tests/reference/test_parity.py --sqlite-only   # the SQLite half only (no server): the rule set read back from the live database

Three layers, each failing LOUDLY (a named difference, never a count alone):

  1. STRUCTURE  both databases are built from db/schema.sql and READ BACK (sqlite_master; pg_trigger, pg_proc, pg_index, pg_constraint), not taken from the
                generator's own bookkeeping. Compared: tables and columns, indexes, foreign keys, CHECK constraints, and for every trigger its name, table,
                BEFORE/AFTER, event, UPDATE OF columns and RAISE message text (in order). A trigger, index, table or message that exists on one engine only,
                or whose text differs, fails the run. The totals must also equal db/schema.sql's own count (a rule dropped on both sides fails too).
  2. CASES      the whole oracle (tests/reference/test_schema.py, 971 cases) runs on both engines in this one process. Case N must have the same label and the same
                verdict on both; a refusal must carry the same message text. A case that passes on one engine only is drift.
  3. PROOF      every trigger must be PROVEN by a case. A rule that raises is proven by a case whose statement Postgres refused *by that trigger* (the error's
                DETAIL names it) and whose expected message the case pins; SQLite gives the same message for the same case (layer 2). A rule that only cascades
                (writes audit rows, locks evidence, ...) is proven by a passing case during which Postgres ran that trigger (pg_stat_user_functions). A trigger
                no case proves fails the run unless it is listed in tests/reference/parity_unproven.txt with its reason (the list may only shrink).

Same-event FIRING ORDER is proven by tests/reference/test_trigger_order.py, not repeated here.
Section 4 (REOS-198) runs the 36 metrics on Postgres and compares them with the figures SQLite computed (tests/reference/test_analytics_parity.py).
Exit: 0 no drift and every trigger proven (or listed), 1 drift or an unproven trigger, 2 Postgres could not be used.
"""
import ast, collections, os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..", "..")
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(ROOT, "tools"))
import dialect
import gen_pg_schema as g

SQLITE_ONLY = "--sqlite-only" in sys.argv
WRITE = "--write" in sys.argv
ORACLE = os.path.join(HERE, "test_schema.py")
SCHEMA = os.path.join(ROOT, "db", "schema.sql")
TABLE_FILE = os.path.join(ROOT, "docs", "proposals", "postgres-parity-table.md")
UNPROVEN_FILE = os.path.join(HERE, "parity_unproven.txt")
EXTRA = os.path.join(HERE, "parity_cases.py")

problems = []          # every one is printed; any one fails the run


def drift(msg):
    problems.append(msg)
    print(f"  DRIFT  {msg}")


def section(t):
    print(f"\n{t}")


# ---------------------------------------------------------------------------------------------- read-back of both engines
def sqlite_rules(schema_text):
    import sqlite3
    db = sqlite3.connect(":memory:")
    db.executescript(schema_text)
    out = {"tables": {}, "indexes": {}, "triggers": {}, "fk": {}, "checks": {}}
    for (t,) in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\'"):
        out["tables"][t] = [r[1] for r in db.execute(f'PRAGMA table_info("{t}")')]
        out["fk"][t] = len(db.execute(f'PRAGMA foreign_key_list("{t}")').fetchall())
        ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (t,)).fetchone()[0]
        out["checks"][t] = len(re.findall(r"\bCHECK\s*\(", ddl))
    for name, tbl, sql in db.execute("SELECT name, tbl_name, sql FROM sqlite_master WHERE type='index' AND sql IS NOT NULL"):
        out["indexes"][name] = (tbl, bool(re.match(r"CREATE\s+UNIQUE", sql, re.I)))
    for name, tbl, sql in db.execute("SELECT name, tbl_name, sql FROM sqlite_master WHERE type='trigger' ORDER BY rowid"):
        head = re.match(r"CREATE\s+TRIGGER\s+\w+\s+(BEFORE|AFTER)\s+(INSERT|UPDATE|DELETE)(?:\s+OF\s+([\w\s,]+?))?\s+ON\s+(\w+)", sql, re.I)
        cols = tuple(sorted(c.strip() for c in head.group(3).split(","))) if head.group(3) else ()
        msgs = [m.replace("''", "'") for m in re.findall(r"RAISE\s*\(\s*ABORT\s*,\s*'((?:[^']|'')*)'\s*\)", sql)]
        out["triggers"][name] = {"table": tbl, "timing": head.group(1).upper(), "event": head.group(2).upper(), "of": cols, "messages": msgs}
    return out


def pg_rules(backend, mutate=None):
    backend._n = max(backend._n, 899)      # its own schema name: the oracle's backend instances count from 1 in the same process
    db = backend.connect(SCHEMA)
    cur = db.conn.cursor()
    if mutate:                             # test_parity_selftest.py damages the live Postgres schema here, to prove the read-back sees it
        mutate(cur)
    cur.execute("SELECT current_schema()")
    sch = cur.fetchone()[0]
    out = {"tables": {}, "indexes": {}, "triggers": {}, "fk": {}, "checks": {}}
    cur.execute("SELECT table_name, column_name FROM information_schema.columns WHERE table_schema=%s ORDER BY table_name, ordinal_position", (sch,))
    for t, c in cur.fetchall():
        out["tables"].setdefault(t, []).append(c)
    for t in out["tables"]:
        out["fk"][t] = out["checks"][t] = 0
    cur.execute("SELECT conrelid::regclass::text, contype FROM pg_constraint WHERE connamespace=%s::regnamespace AND contype IN ('f','c')", (sch,))
    for rel, kind in cur.fetchall():
        t = rel.split(".")[-1].strip('"')
        out["fk" if kind == "f" else "checks"][t] += 1
    cur.execute("""SELECT i.relname, t.relname, x.indisunique FROM pg_index x JOIN pg_class i ON i.oid=x.indexrelid JOIN pg_class t ON t.oid=x.indrelid
                   WHERE t.relnamespace=%s::regnamespace AND NOT x.indisprimary AND NOT EXISTS (SELECT 1 FROM pg_constraint c WHERE c.conindid=x.indexrelid)""", (sch,))
    for name, tbl, uniq in cur.fetchall():
        out["indexes"][name] = (tbl, uniq)
    cur.execute("""SELECT tg.tgname, c.relname, tg.tgtype, tg.tgattr::int2[], p.prosrc, c.oid FROM pg_trigger tg JOIN pg_class c ON c.oid=tg.tgrelid
                   JOIN pg_proc p ON p.oid=tg.tgfoid WHERE NOT tg.tgisinternal AND c.relnamespace=%s::regnamespace""", (sch,))
    for tgname, rel, tgtype, attrs, src, reloid in cur.fetchall():
        name = re.sub(r"^t\d+_", "", tgname)
        timing = "BEFORE" if tgtype & 2 else "AFTER"
        events = [e for bit, e in ((4, "INSERT"), (8, "DELETE"), (16, "UPDATE")) if tgtype & bit]
        cols = ()
        if attrs:
            cur.execute("SELECT attname FROM pg_attribute WHERE attrelid=%s AND attnum = ANY(%s)", (reloid, list(attrs)))
            cols = tuple(sorted(r[0] for r in cur.fetchall()))
        msgs = [m.replace("''", "'") for m in re.findall(r"MESSAGE = '((?:[^']|'')*)'", src)]
        if len(events) != 1:
            drift(f"Postgres trigger {name} fires on {events}; the contract has one event per trigger")
        out["triggers"][name] = {"table": rel, "timing": timing, "event": events[0] if events else "?", "of": cols, "messages": msgs}
    return out


def diff_sets(label, a, b):
    for k in sorted(set(a) - set(b)):
        drift(f"{label} {k}: in SQLite only")
    for k in sorted(set(b) - set(a)):
        drift(f"{label} {k}: in Postgres only")


def compare_structure(sq, pg, src_counts):
    diff_sets("table", sq["tables"], pg["tables"])
    for t in sorted(set(sq["tables"]) & set(pg["tables"])):
        if sq["tables"][t] != pg["tables"][t]:
            drift(f"table {t}: columns differ: SQLite {sq['tables'][t]} / Postgres {pg['tables'][t]}")
        if sq["fk"][t] != pg["fk"][t]:
            drift(f"table {t}: {sq['fk'][t]} foreign keys in SQLite, {pg['fk'][t]} in Postgres")
        if sq["checks"][t] != pg["checks"][t]:
            drift(f"table {t}: {sq['checks'][t]} CHECK constraints in SQLite, {pg['checks'][t]} in Postgres")
    diff_sets("index", sq["indexes"], pg["indexes"])
    for k in sorted(set(sq["indexes"]) & set(pg["indexes"])):
        if sq["indexes"][k] != pg["indexes"][k]:
            drift(f"index {k}: SQLite {sq['indexes'][k]} / Postgres {pg['indexes'][k]} (table, unique)")
    diff_sets("trigger", sq["triggers"], pg["triggers"])
    for k in sorted(set(sq["triggers"]) & set(pg["triggers"])):
        a, b = sq["triggers"][k], pg["triggers"][k]
        for f in ("table", "timing", "event", "of", "messages"):
            if a[f] != b[f]:
                drift(f"trigger {k}: {f} differs: SQLite {a[f]!r} / Postgres {b[f]!r}")
    # the totals must also be what db/schema.sql says, so a rule dropped from BOTH sides cannot pass
    for key, have in (("tables", len(sq["tables"])), ("indexes", len(sq["indexes"])), ("triggers", len(sq["triggers"]))):
        if have != src_counts[key]:
            drift(f"SQLite has {have} {key}, db/schema.sql declares {src_counts[key]}")
    for key, have in (("tables", len(pg["tables"])), ("indexes", len(pg["indexes"])), ("triggers", len(pg["triggers"]))):
        if have != src_counts[key]:
            drift(f"Postgres has {have} {key}, db/schema.sql declares {src_counts[key]}")


# ---------------------------------------------------------------------------------------------------------- oracle runs
def run_oracle(engine):
    """Execute test_schema.py one top-level statement at a time on one engine. Returns (RESULTS, per-case trace)."""
    src = open(ORACLE, encoding="utf-8").read()
    tree = ast.parse(src)
    ns = {"__name__": "__parity__", "__file__": ORACLE}
    saved = sys.argv
    sys.argv = [ORACLE, "--dialect", engine]
    trace, cases = [], []                      # trace: one entry per statement a case executed; cases: (result, trace slice)
    if engine == "postgres":
        install_trace(trace)
    seen = start = 0                           # start: the trace index where the previous case ended; a case owns the statements run since then (setup, then the check)
    nodes = list(tree.body)
    if os.path.exists(EXTRA):                  # parity-only cases (see the header of parity_cases.py), run in the oracle's own namespace after its last case
        nodes = nodes[:-1] + ast.parse(open(EXTRA, encoding="utf-8").read()).body + nodes[-1:] if _ends_with_exit(nodes) else nodes + ast.parse(open(EXTRA, encoding="utf-8").read()).body
    try:
        for node in nodes:
            if isinstance(node, ast.Expr) and isinstance(node.value, ast.Call) and getattr(node.value.func, "attr", "") == "exit":
                break
            if (isinstance(node, ast.Expr) and isinstance(node.value, ast.Call) and getattr(node.value.func, "id", "") == "print"
                    and node.value.args and isinstance(node.value.args[0], ast.Constant) and isinstance(node.value.args[0].value, str)):
                ns["SECTION"] = node.value.args[0].value.strip()
            mark = len(trace)
            try:
                with _quiet():
                    exec(compile(ast.Module([node], []), ORACLE, "exec"), ns)
            except Exception as e:
                if isinstance(e, ModuleNotFoundError) or type(e).__name__ == "OperationalError":
                    raise
                drift(f"{engine}: oracle statement at line {node.lineno} raised {type(e).__name__}: {e}")
            results = ns.get("RESULTS", [])
            for r in results[seen:]:
                cases.append((r, trace[start:]))
                start = len(trace)
            seen = len(results)
    finally:
        sys.argv = saved
    return cases


def _ends_with_exit(nodes):
    n = nodes[-1]
    return isinstance(n, ast.Expr) and isinstance(n.value, ast.Call) and getattr(n.value.func, "attr", "") == "exit"


class _quiet:
    def __enter__(self):
        self.o = sys.stdout
        sys.stdout = open(os.devnull, "w")

    def __exit__(self, *a):
        sys.stdout.close()
        sys.stdout = self.o


def install_trace(trace):
    """Wrap PgConnection.execute so each statement records (trigger functions that ran, trigger that refused it)."""
    orig_connect = dialect.PostgresBackend.connect
    orig_exec = dialect.PgConnection.execute

    def connect(self, schema_path):
        db = orig_connect(self, schema_path)
        cur = db.conn.cursor()
        cur.execute("SET track_functions = 'all'")
        db._fn = {}
        return db

    def execute(self, sql, params=()):
        refused = None
        try:
            cur = orig_exec(self, sql, params)
        except dialect.Blocked as e:
            refused = getattr(e, "trigger", None)
            raise
        finally:
            c = self.conn.cursor()
            c.execute("SELECT pg_stat_force_next_flush()")
            c.execute("SELECT funcname, calls FROM pg_stat_user_functions WHERE schemaname = current_schema()")
            now = dict(c.fetchall())
            fired = {re.sub(r"^t\d+_", "", f) for f, n in now.items() if n > self._fn.get(f, 0) and re.match(r"t\d+_", f)}
            self._fn = now
            trace.append((fired, refused))
        return cur

    dialect.PostgresBackend.connect = connect
    dialect.PgConnection.execute = execute
    orig_map = dialect.PgConnection._map

    def _map(e):
        err = orig_map(e)
        if getattr(e, "pgcode", None) == "RE001":
            err.trigger = re.sub(r"^t\d+_", "", e.diag.message_detail or "")
        return err

    dialect.PgConnection._map = staticmethod(_map)


# -------------------------------------------------------------------------------------------------------------- layers 2, 3
def compare_cases(sq_cases, pg_cases):
    if len(sq_cases) != len(pg_cases):
        drift(f"the oracle produced {len(sq_cases)} cases on SQLite and {len(pg_cases)} on Postgres")
    for engine, cases in (("SQLite", sq_cases), ("Postgres", pg_cases)):
        for n, (r, _) in enumerate(cases, 1):
            if not r[2]:
                drift(f"case {n} '{r[1]}' FAILS on {engine}: {r[3]}")
    for n, ((a, _), (b, _)) in enumerate(zip(sq_cases, pg_cases), 1):
        if (a[0], a[1]) != (b[0], b[1]):
            drift(f"case {n}: SQLite ran '{a[1]}', Postgres ran '{b[1]}'")
            continue
        if bool(a[2]) != bool(b[2]):
            drift(f"case {n} '{a[1]}': {'passes' if a[2] else 'FAILS'} on SQLite, {'passes' if b[2] else 'FAILS'} on Postgres  (SQLite: {a[3]} / Postgres: {b[3]})")
        elif a[5] is False and a[3] != b[3] and not (a[3].startswith("blocked: ") and any(w in a[3] for w in ("constraint failed", "CHECK", "UNIQUE", "FOREIGN KEY", "NOT NULL"))):
            drift(f"case {n} '{a[1]}': the refusal reads '{a[3]}' on SQLite and '{b[3]}' on Postgres")


def prove(sq_cases, pg_cases, sq):
    """{trigger: {"kind", "case", "evaluated"}} from the Postgres trace; a case counts only if it passes on BOTH engines."""
    proof = {t: {"kind": "raise" if sq["triggers"][t]["messages"] else "cascade", "case": None, "evaluated": 0, "rank": 0} for t in sq["triggers"]}
    for n, ((a, _), (b, trace)) in enumerate(zip(sq_cases, pg_cases), 1):
        if not (a[2] and b[2]):
            continue
        label = f"#{n} {b[1]}"
        refused_by = [r for _, r in trace if r]
        for fired, _ in trace:
            for t in fired:
                if t in proof:
                    proof[t]["evaluated"] += 1
        if b[5] is False and b[4] and refused_by:                  # a refusal whose message the case pins
            t = refused_by[-1]
            if t in proof and proof[t]["kind"] == "raise" and proof[t]["case"] is None and any(b[4] in m for m in sq["triggers"][t]["messages"]):
                proof[t]["case"] = label
        elif b[5] is not False:                                     # an assertion about rows a cascade wrote (rank 2), or an allowed statement (rank 1, marked '*')
            rank = 2 if b[5] is None else 1
            for fired, _ in trace:
                for t in fired:
                    if t in proof and proof[t]["kind"] == "cascade" and proof[t]["rank"] < rank:
                        proof[t]["rank"], proof[t]["case"] = rank, label + ("" if rank == 2 else "*")
    return proof


def load_unproven():
    out = {}
    if os.path.exists(UNPROVEN_FILE):
        for line in open(UNPROVEN_FILE, encoding="utf-8"):
            line = line.strip()
            if line and not line.startswith("#"):
                name, _, why = line.partition(" ")
                out[name] = why.strip()
    return out


def write_table(sq, pg, proof, unproven, sq_n, pg_n):
    rows = []
    for t, info in sq["triggers"].items():
        p = proof.get(t, {})
        rule = "; ".join(info["messages"]) if info["messages"] else "(cascade: writes rows, no refusal)"
        status = "proven" if p.get("case") else ("listed unproven" if t in unproven else "**UNPROVEN**")
        rows.append((info["table"], t, f"{info['timing']} {info['event']}" + (f" OF {', '.join(info['of'])}" if info["of"] else ""), rule, p.get("case") or "", status))
    rows.sort()
    n_proven = sum(1 for r in rows if r[5] == "proven")
    text = [
        "# SQLite / Postgres rule parity table (REOS-198)", "",
        "Generated by `python3 tests/reference/test_parity.py --write`. **Do not edit by hand.** Both engines are built from `db/schema.sql` and read back; "
        "the run fails on any difference (see the header of `tests/reference/test_parity.py`).", "",
        f"**{len(sq['triggers'])} triggers on SQLite, {len(pg['triggers'])} on Postgres; {len(problems)} differences. {n_proven} of {len(rows)} triggers are proven by an oracle case "
        f"({sq_n} cases on SQLite, {pg_n} on Postgres, the same verdict on every one); {sum(1 for r in rows if r[5] == 'listed unproven')} are listed as unproven, "
        f"{sum(1 for r in rows if r[5] == '**UNPROVEN**')} are unlisted.**", "",
        f"Also compared and equal: {len(sq['tables'])} tables with their columns, {sum(sq['fk'].values())} foreign keys, {sum(sq['checks'].values())} CHECK constraints, {len(sq['indexes'])} indexes.", "",
        "Proof: a rule that raises is proven by a case Postgres refused *by that trigger* with the message the case pins (SQLite gives the same message for the same case). "
        "A cascade is proven by a passing case in which Postgres ran the trigger; `*` marks a trigger that ran during an allowed statement without a row assertion of its own.", "",
        "| Table | Trigger | When | Rule text | Proving oracle case | Status |", "|---|---|---|---|---|---|"]
    text += [f"| {a} | {b} | {c} | {d.replace('|', '/')} | {e.replace('|', '/')} | {f} |" for a, b, c, d, e, f in rows]
    open(TABLE_FILE, "w", encoding="utf-8").write("\n".join(text) + "\n")
    print(f"\nwrote {os.path.relpath(TABLE_FILE)}")


def main():
    schema_text = open(SCHEMA, encoding="utf-8").read()
    src_counts = {"tables": len(re.findall(r"(?m)^CREATE TABLE\b", schema_text)), "indexes": len(re.findall(r"(?m)^CREATE (?:UNIQUE )?INDEX\b", schema_text)),
                  "triggers": len(re.findall(r"(?m)^CREATE TRIGGER\b", schema_text))}
    section(f"1. Structure: db/schema.sql declares {src_counts['tables']} tables, {src_counts['indexes']} indexes, {src_counts['triggers']} triggers")
    sq = sqlite_rules(schema_text)
    print(f"  SQLite read back: {len(sq['tables'])} tables, {len(sq['indexes'])} indexes, {len(sq['triggers'])} triggers "
          f"({sum(1 for t in sq['triggers'].values() if t['messages'])} raise, {sum(1 for t in sq['triggers'].values() if not t['messages'])} cascade only)")
    if SQLITE_ONLY:
        for key in ("tables", "indexes", "triggers"):
            if len(sq[key]) != src_counts[key]:
                drift(f"SQLite has {len(sq[key])} {key}, db/schema.sql declares {src_counts[key]}")
        return finish(None)
    try:
        backend = dialect.backend("postgres")
        import psycopg2                                                # noqa: F401
    except ModuleNotFoundError as e:
        print(f"cannot run against Postgres: {e}. Install tests/reference/requirements-postgres.txt or pass --sqlite-only", file=sys.stderr)
        return 2
    try:
        pg = pg_rules(backend)
    except Exception as e:
        if type(e).__name__ in ("OperationalError", "RuntimeError"):
            print(f"cannot use Postgres: {e}", file=sys.stderr)
            return 2
        raise
    print(f"  Postgres read back: {len(pg['tables'])} tables, {len(pg['indexes'])} indexes, {len(pg['triggers'])} triggers")
    compare_structure(sq, pg, src_counts)
    print(f"  {'no differences' if not problems else str(len(problems)) + ' difference(s) so far'}")

    section("2. Cases: the oracle on both engines")
    sq_cases = run_oracle("sqlite")
    pg_cases = run_oracle("postgres")
    before = len(problems)
    compare_cases(sq_cases, pg_cases)
    print(f"  {len(sq_cases)} cases on SQLite, {len(pg_cases)} on Postgres; {len(problems) - before} difference(s)")

    section("3. Proof: which case proves each trigger")
    proof = prove(sq_cases, pg_cases, sq)
    unproven = load_unproven()
    missing = sorted(t for t, p in proof.items() if not p["case"])
    for t in missing:
        if t not in unproven:
            drift(f"trigger {t} ({proof[t]['kind']}, table {sq['triggers'][t]['table']}) is proven by no oracle case; add a case or list it in tests/reference/parity_unproven.txt with a reason")
    for t in sorted(set(unproven) - set(missing)):
        drift(f"tests/reference/parity_unproven.txt lists {t}, which is now proven or no longer exists: remove the line")
    n_proven = len(proof) - len(missing)
    print(f"  {n_proven} of {len(proof)} triggers proven ({sum(1 for p in proof.values() if p['kind'] == 'raise' and p['case'])} raising rules by a refusal, "
          f"{sum(1 for p in proof.values() if p['kind'] == 'cascade' and p['case'])} cascades by a run); {len(missing)} unproven, {len([t for t in missing if t in unproven])} of them listed")
    if WRITE:
        write_table(sq, pg, proof, unproven, len(sq_cases), len(pg_cases))

    section("4. Metrics: seed_and_query on Postgres (REOS-198)")
    import test_analytics_parity as ap
    before = len(problems)
    for p in ap.run(log=lambda m: print("  " + m)):
        drift("metrics: " + p)
    if len(problems) > before:
        print(f"  {len(problems) - before} metric difference(s)")
    return finish(proof)


def finish(proof):
    print()
    if problems:
        print(f"PARITY FAILED: {len(problems)} problem(s)")
        return 1
    print("PARITY OK: no drift between SQLite and Postgres" + ("" if proof is None else "; every trigger proven or listed; every metric equal"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
