#!/usr/bin/env python3
"""SQLite -> PostgreSQL data migration for ReleaseOS (REOS-198, plan: docs/proposals/postgres-port-plan.md).

SQLite stays the shipped engine; this tool is the way existing data MOVES once the Postgres track is switched on. It never
touches the source (opened read-only) and never writes credentials anywhere: the DSN comes from --dsn or REOS_PG_DSN.

    python3 tools/migrate_sqlite_to_pg.py migrate data/releasemgmt.db --schema reos            # migrate, verify, commit
    python3 tools/migrate_sqlite_to_pg.py migrate data/releasemgmt.db --schema reos --rehearse # same, then ROLL BACK (nothing is kept)
    python3 tools/migrate_sqlite_to_pg.py verify  data/releasemgmt.db --schema reos            # re-check a migrated database, read-only
    python3 tools/migrate_sqlite_to_pg.py migrate SRC --schema S --report out.md               # also write the verification table

What `migrate` does, in ONE Postgres transaction (a failure leaves nothing behind):
  1. refuses a source that is not at the schema of db/schema.sql (tables or columns differ), has foreign-key violations, or whose
     audit chain does not verify (moving a broken chain would hide it);
  2. creates the schema generated from db/schema.sql by tools/gen_pg_schema.py: tables first, with NO foreign keys, indexes or triggers;
  3. copies every table. Values are checked against the Postgres column type and never silently changed: a text in an INTEGER column,
     a float with a fraction in a bigint column, a blob, or a NUL character stops the run and names table, column and row;
  4. then adds the foreign keys (Postgres validates every row: that is the FK integrity check), the indexes (unique ones validate the data
     again) and last the triggers, so no rule fires on historic rows and the audit rows are copied exactly as sealed;
  5. moves identity sequences past the highest id (and past SQLite's sqlite_sequence, which can be higher after deletes);
  6. verifies: row count and an order-independent SHA-256 digest per table, source against target; the audit hash chain of every
     workspace re-verified on Postgres with tools/verify_audit_chain.py's own functions; every foreign key validated; trigger names equal
     to the source's. Any difference rolls the transaction back and exits 1.
Exit: 0 migrated and verified (or rehearsed), 1 refused or a difference was found, 2 the run could not be done (no server, no driver).
"""
import argparse, hashlib, json, os, re, sqlite3, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import gen_pg_schema as g
import verify_audit_chain as vac

DEFAULT_DSN = "postgresql://postgres:postgres@localhost:5432/reos_oracle"
BATCH = 2000
MAX_VALUE_ERRORS = 20


class Refused(Exception):
    """The migration (or verification) found a problem in the data or the schema: exit 1."""


# --------------------------------------------------------------------------------------------------------------- source
def open_source(path):
    if not os.path.exists(path):
        raise FileNotFoundError(path)
    return sqlite3.connect(f"file:{path}?mode=ro", uri=True)


def source_tables(src):
    """{table: [(column, declared type)]} in the source's column order."""
    out = {}
    for (t,) in src.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name"):
        out[t] = [(r[1], (r[2] or "").upper()) for r in src.execute(f'PRAGMA table_info("{t}")')]
    return out


def source_triggers(src):
    return sorted(n for (n,) in src.execute("SELECT name FROM sqlite_master WHERE type='trigger'"))


def check_source(src, gen):
    """Raise Refused when the source is not a ReleaseOS database at the schema of db/schema.sql."""
    problems = []
    tables = source_tables(src)
    expected = {s.name for s in gen.statements if s.kind == "table"}
    for t in sorted(expected - set(tables)):
        problems.append(f"the source has no table {t} (a database behind the current upgrade level?)")
    for t in sorted(set(tables) - expected):
        problems.append(f"the source has a table {t} that db/schema.sql does not define")
    expected_triggers = sorted(t["name"] for t in gen.triggers)
    have = source_triggers(src)
    if have != expected_triggers:
        problems.append("the source's trigger names differ from db/schema.sql: missing "
                        f"{sorted(set(expected_triggers) - set(have))[:5]}, extra {sorted(set(have) - set(expected_triggers))[:5]}")
    violations = src.execute("PRAGMA foreign_key_check").fetchall()
    if violations:
        problems.append(f"the source has {len(violations)} foreign-key violation(s), first: table {violations[0][0]} rowid {violations[0][1]} references {violations[0][2]}")
    if problems:
        raise Refused("source refused:\n  " + "\n  ".join(problems))
    return tables


# ---------------------------------------------------------------------------------------------------------------- target
def connect(dsn):
    try:
        import psycopg2
    except ModuleNotFoundError as e:
        raise SystemExit(f"cannot run: {e}. Install tests/reference/requirements-postgres.txt") from None
    return psycopg2, psycopg2.connect(dsn)


def column_types(cur, schema):
    cur.execute("SELECT table_name, column_name, data_type, udt_name, is_identity FROM information_schema.columns "
                "WHERE table_schema = %s ORDER BY table_name, ordinal_position", (schema,))
    out = {}
    for t, c, dt, udt, ident in cur.fetchall():
        out.setdefault(t, []).append((c, "citext" if udt == "citext" else dt, ident == "YES"))
    return out


def coerce(value, pgtype, where):
    """A value from SQLite for a Postgres column of `pgtype`; raises ValueError when it would have to be changed silently."""
    if value is None:
        return None
    if pgtype == "bigint":
        if isinstance(value, int) and not isinstance(value, bool):
            return value
        if isinstance(value, float) and value.is_integer():
            return int(value)
        raise ValueError(f"{where}: {value!r} is not an integer (column is bigint)")
    if pgtype == "double precision":
        if isinstance(value, (int, float)) and not isinstance(value, bool):
            return float(value)
        raise ValueError(f"{where}: {value!r} is not a number (column is double precision)")
    if isinstance(value, str):
        if "\x00" in value:
            raise ValueError(f"{where}: the text contains a NUL character, which Postgres cannot store")
        return value
    raise ValueError(f"{where}: {type(value).__name__} {value!r} in a text column")


def copy_table(cur, extras, src, table, src_cols, pg_cols, schema):
    names = [c for c, _ in src_cols]
    if names != [c for c, _, _ in pg_cols]:
        raise Refused(f"table {table}: the source columns {names} differ from the generated Postgres columns {[c for c, _, _ in pg_cols]}")
    types = [t for _, t, _ in pg_cols]
    insert = f'INSERT INTO "{schema}"."{table}" (' + ",".join(f'"{c}"' for c in names) + ") VALUES %s"
    errors, n = [], 0
    batch = []
    for rowid, row in enumerate(src.execute(f'SELECT * FROM "{table}"'), 1):
        try:
            batch.append(tuple(coerce(v, ty, f"{table}.{c} row {rowid}") for v, ty, c in zip(row, types, names)))
        except ValueError as e:
            errors.append(str(e))
            if len(errors) >= MAX_VALUE_ERRORS:
                break
            continue
        if len(batch) >= BATCH:
            extras.execute_values(cur, insert, batch, page_size=BATCH)
            n += len(batch)
            batch = []
    if errors:
        raise Refused(f"table {table}: {len(errors)}{'+' if len(errors) >= MAX_VALUE_ERRORS else ''} value(s) cannot be moved without changing them:\n  " + "\n  ".join(errors))
    if batch:
        extras.execute_values(cur, insert, batch, page_size=BATCH)
        n += len(batch)
    return n


def reset_sequences(cur, src, schema, columns):
    """Next identity value = past the highest id and past SQLite's own counter."""
    fixed = {}
    seq = dict(src.execute("SELECT name, seq FROM sqlite_sequence").fetchall()) if src.execute(
        "SELECT 1 FROM sqlite_master WHERE name='sqlite_sequence'").fetchone() else {}
    for table, cols in columns.items():
        for c, _, ident in cols:
            if ident:
                cur.execute(f'SELECT COALESCE(MAX("{c}"), 0) FROM "{schema}"."{table}"')
                top = max(cur.fetchone()[0], seq.get(table, 0))
                cur.execute("SELECT setval(pg_get_serial_sequence(%s, %s), %s, %s)", (f'"{schema}"."{table}"', c, max(top, 1), top > 0))
                fixed[table] = top
    return fixed


# ------------------------------------------------------------------------------------------------------------ verifying
def table_digest(rows):
    """(row count, order-independent digest): each row is hashed from its JSON, the hashes are summed mod 2**256."""
    total, n = 0, 0
    for row in rows:
        blob = json.dumps(list(row), separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")
        total = (total + int.from_bytes(hashlib.sha256(blob).digest(), "big")) % (1 << 256)
        n += 1
    return n, f"{total:064x}"


def pg_rows(conn, schema, table, names, psycopg2):
    cur = conn.cursor(name=f"v_{abs(hash(table))}")           # server-side cursor: the load-test database has 100 000 audit rows
    cur.itersize = 5000
    cur.execute(f'SELECT ' + ",".join(f'"{c}"' for c in names) + f' FROM "{schema}"."{table}"')
    yield from cur
    cur.close()


class PgAdapter:
    """What tools/verify_audit_chain.py needs from a connection: execute(sql, params).fetchone()/iteration, with SQLite syntax."""

    def __init__(self, conn, schema, idents):
        self.conn, self.schema, self.idents = conn, schema, idents

    def execute(self, sql, params=()):
        s = g.translate_sql(sql, self.idents, "audit chain")
        s = s.replace("?", "%s")
        cur = self.conn.cursor()
        cur.execute(s, tuple(params) if params else None)
        return cur


def verify(src, conn, schema, gen, psycopg2, tables=None):
    """Compare source and target. Returns (rows for the report, list of differences). Never raises on a difference."""
    tables = tables or source_tables(src)
    cur = conn.cursor()
    columns = column_types(cur, schema)
    diffs, rows = [], []
    for t in sorted(tables):
        names = [c for c, _ in tables[t]]
        if t not in columns:
            diffs.append(f"table {t} is missing in the target")
            continue
        sn, sd = table_digest(src.execute(f'SELECT * FROM "{t}"'))
        pn, pd = table_digest(pg_rows(conn, schema, t, names, psycopg2))
        ok = (sn, sd) == (pn, pd)
        rows.append((t, sn, pn, sd[:16], pd[:16], ok))
        if sn != pn:
            diffs.append(f"table {t}: {sn} rows in the source, {pn} in the target")
        elif sd != pd:
            diffs.append(f"table {t}: the row contents differ (digest {sd[:12]} against {pd[:12]})")
    # audit chains: Postgres must give the verdict SQLite gives, row for row
    cur.execute(f'SET search_path TO "{schema}", public')
    adapter = PgAdapter(conn, schema, gen.idents)
    chains = [r[0] for r in src.execute("SELECT COALESCE(WorkspaceId, '*') FROM AuditEvents UNION SELECT ChainId FROM AuditChainHeads ORDER BY 1")]
    chain_rows = []
    for c in chains:
        a, b = vac.verify_chain(src, c), vac.verify_chain(adapter, c)
        chain_rows.append((c, a, b))
        if a != b:
            diffs.append(f"audit chain {c}: SQLite says {a['status']} ({a['sealed']} sealed), Postgres says {b['status']} ({b['sealed']} sealed, first bad {b['first_bad']})")
        elif b["status"] != "Verified":
            diffs.append(f"audit chain {c} does not verify (on both engines): first bad row {b['first_bad']}")
    # foreign keys: every one present and validated
    cur.execute("SELECT count(*), count(*) FILTER (WHERE convalidated) FROM pg_constraint WHERE contype = 'f' AND connamespace = %s::regnamespace", (schema,))
    fk_total, fk_valid = cur.fetchone()
    expected_fk = gen.counts["foreign keys"]
    if fk_total != expected_fk or fk_valid != fk_total:
        diffs.append(f"foreign keys: {fk_total} present ({fk_valid} validated), db/schema.sql has {expected_fk}")
    # triggers: the same names as the source
    cur.execute("SELECT regexp_replace(tgname, '^t[0-9]+_', '') FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN "
                "(SELECT oid FROM pg_class WHERE relnamespace = %s::regnamespace)", (schema,))
    pg_trig = sorted(r[0] for r in cur.fetchall())
    if pg_trig != source_triggers(src):
        diffs.append(f"triggers: Postgres has {len(pg_trig)}, the source has {len(source_triggers(src))}; differing names {sorted(set(pg_trig) ^ set(source_triggers(src)))[:6]}")
    cur.execute("SELECT count(*) FROM pg_indexes WHERE schemaname = %s", (schema,))
    return {"tables": rows, "chains": chain_rows, "fk": (fk_total, fk_valid), "triggers": len(pg_trig), "indexes": cur.fetchone()[0]}, diffs


def report_text(src_path, schema, result, diffs, rehearse):
    r = result
    lines = [f"# SQLite to Postgres migration report", "",
             f"Source `{os.path.basename(src_path)}` into schema `{schema}`" + (" (rehearsal: rolled back)" if rehearse else ""), "",
             f"**Result: {'zero differences' if not diffs else str(len(diffs)) + ' difference(s)'}.** "
             f"{sum(x[1] for x in r['tables'])} rows in {len(r['tables'])} tables; {r['fk'][1]} of {r['fk'][0]} foreign keys validated; "
             f"{r['triggers']} triggers; {r['indexes']} indexes; {len(r['chains'])} audit chain(s) verified on both engines.", "",
             "| Table | Source rows | Target rows | Source digest | Target digest | Equal |", "|---|---:|---:|---|---|---|"]
    lines += [f"| {t} | {a} | {b} | `{sd}` | `{pd}` | {'yes' if ok else '**NO**'} |" for t, a, b, sd, pd, ok in r["tables"]]
    lines += ["", "| Audit chain | Sealed rows | SQLite | Postgres |", "|---|---:|---|---|"]
    lines += [f"| {c} | {b['sealed']} | {a['status']} | {b['status']} |" for c, a, b in r["chains"]]
    if diffs:
        lines += ["", "## Differences", ""] + [f"- {d}" for d in diffs]
    return "\n".join(lines) + "\n"


# ------------------------------------------------------------------------------------------------------------- migrate
def migrate(src_path, dsn, schema, rehearse=False, replace=False, report=None, log=print):
    src = open_source(src_path)
    gen = g.generate()
    problems = g.check(gen)
    if problems:
        raise Refused("the Postgres schema cannot be produced: " + "; ".join(problems))
    tables = check_source(src, gen)
    for chain in [r[0] for r in src.execute("SELECT COALESCE(WorkspaceId, '*') FROM AuditEvents UNION SELECT ChainId FROM AuditChainHeads")]:
        res = vac.verify_chain(src, chain)
        if res["status"] != "Verified":
            raise Refused(f"source refused: the audit chain {chain} does not verify (first bad row {res['first_bad']}); fix or explain it before moving it")
    psycopg2, conn = connect(dsn)
    from psycopg2 import extras
    conn.autocommit = False
    cur = conn.cursor()
    try:
        cur.execute("SELECT 1 FROM pg_namespace WHERE nspname = %s", (schema,))
        if cur.fetchone():
            if not replace:
                raise Refused(f'schema "{schema}" already exists in the target; pass --replace to drop it first')
            cur.execute(f'DROP SCHEMA "{schema}" CASCADE')
        cur.execute(f'CREATE SCHEMA "{schema}"')
        by_kind = lambda *k: [s for s in gen.statements if s.kind in k]
        for s in by_kind("extension", "function", "aggregate", "table"):
            cur.execute("SET search_path TO " + ("public" if s.kind == "extension" else f'"{schema}", public'))
            cur.execute(s.sql)
        cur.execute(f'SET search_path TO "{schema}", public')
        columns = column_types(cur, schema)
        copied = {}
        for t in sorted(tables):
            copied[t] = copy_table(cur, extras, src, t, tables[t], columns[t], schema)
        log(f"copied {sum(copied.values())} rows in {len(copied)} tables")
        for s in by_kind("foreign-key", "index", "trigger-function", "trigger"):      # constraints validate the data; triggers last, so nothing fires
            cur.execute(s.sql)
        fixed = reset_sequences(cur, src, schema, columns)
        log(f"identity sequences moved on for {len(fixed)} table(s)")
        result, diffs = verify(src, conn, schema, gen, psycopg2, tables)
        if report:
            open(report, "w", encoding="utf-8").write(report_text(src_path, schema, result, diffs, rehearse))
        if diffs:
            raise Refused("verification found differences, nothing was kept:\n  " + "\n  ".join(diffs))
        if rehearse:
            conn.rollback()
            log("rehearsal: zero differences, rolled back")
        else:
            conn.commit()
            log("migrated and verified: zero differences")
        return result
    except BaseException:
        conn.rollback()
        raise
    finally:
        conn.close()


def run_verify(src_path, dsn, schema, report=None):
    src = open_source(src_path)
    gen = g.generate()
    psycopg2, conn = connect(dsn)
    try:
        result, diffs = verify(src, conn, schema, gen, psycopg2)
    finally:
        conn.close()
    if report:
        open(report, "w", encoding="utf-8").write(report_text(src_path, schema, result, diffs, False))
    return result, diffs


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("command", choices=["migrate", "verify"])
    ap.add_argument("source", help="the SQLite database file (opened read-only)")
    ap.add_argument("--dsn", default=os.environ.get("REOS_PG_DSN", DEFAULT_DSN), help="Postgres DSN (default: $REOS_PG_DSN); never put one in git")
    ap.add_argument("--schema", default="reos", help="target schema name (default: reos)")
    ap.add_argument("--rehearse", action="store_true", help="do everything and verify, then roll back")
    ap.add_argument("--replace", action="store_true", help="drop the target schema first if it exists")
    ap.add_argument("--report", help="write the verification table (markdown) here")
    a = ap.parse_args(argv)
    try:
        if a.command == "migrate":
            migrate(a.source, a.dsn, a.schema, a.rehearse, a.replace, a.report)
        else:
            result, diffs = run_verify(a.source, a.dsn, a.schema, a.report)
            if diffs:
                raise Refused("differences:\n  " + "\n  ".join(diffs))
            print(f"verified: {sum(x[1] for x in result['tables'])} rows in {len(result['tables'])} tables, zero differences")
    except Refused as e:
        print(e, file=sys.stderr)
        return 1
    except (FileNotFoundError, sqlite3.Error) as e:
        print(f"cannot read the source: {e}", file=sys.stderr)
        return 2
    except Exception as e:
        if type(e).__name__ in ("OperationalError", "InterfaceError"):
            print(f"cannot reach Postgres: {e}", file=sys.stderr)
            return 2
        raise
    return 0


if __name__ == "__main__":
    sys.exit(main())
