#!/usr/bin/env python3
"""Proves the parity test FAILS when the rule sets drift (REOS-198: "must fail loudly"). Each case damages the live Postgres schema (or the rule text on
the SQLite side) the way a bad port or a forgotten trigger would, reads both engines back with test_parity.py's own functions and demands a named difference.

    python3 tests/reference/test_parity_selftest.py      # needs psycopg2 and REOS_PG_DSN; exit 0 when every damage is detected
"""
import os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.argv = [sys.argv[0]]
import test_parity as tp
import dialect

schema_text = open(tp.SCHEMA, encoding="utf-8").read()
counts = {"tables": len(re.findall(r"(?m)^CREATE TABLE\b", schema_text)), "indexes": len(re.findall(r"(?m)^CREATE (?:UNIQUE )?INDEX\b", schema_text)),
          "triggers": len(re.findall(r"(?m)^CREATE TRIGGER\b", schema_text))}
sq = tp.sqlite_rules(schema_text)
backend = dialect.backend("postgres")
passed = failed = 0


def run(label, mutate=None, sqlite_side=None, expect=None):
    global passed, failed
    tp.problems.clear()
    pg = tp.pg_rules(backend, mutate)
    tp.compare_structure(sqlite_side or sq, pg, counts)
    found = [p for p in tp.problems if expect is None or re.search(expect, p)]
    ok = bool(found) if expect else not tp.problems
    passed += ok
    failed += not ok
    print(f"  {'PASS' if ok else 'FAIL'}  {label:<70} {found[0][:110] if found else ('no difference' if not tp.problems else tp.problems[0][:110])}")
    tp.problems.clear()


print("Parity self-test: the undamaged schema reads back equal")
run("no damage: zero differences")
print("Parity self-test: damage on Postgres is named")
run("a trigger dropped on Postgres", lambda c: c.execute('DROP TRIGGER "t999_trg_Audit_NoUpdate" ON "AuditEvents"'), expect=r"trigger trg_Audit_NoUpdate: in SQLite only")


def add_extra(c):
    c.execute('CREATE FUNCTION zz() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$')
    c.execute('CREATE TRIGGER "t001_trg_Extra" BEFORE INSERT ON "Teams" FOR EACH ROW EXECUTE FUNCTION zz()')


def to_after(c):
    c.execute('DROP TRIGGER "t999_trg_Audit_NoUpdate" ON "AuditEvents"')
    c.execute('CREATE FUNCTION zz() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$')
    c.execute('CREATE TRIGGER "t999_trg_Audit_NoUpdate" AFTER UPDATE ON "AuditEvents" FOR EACH ROW EXECUTE FUNCTION zz()')


def drop_fk(c):
    c.execute("SELECT conname FROM pg_constraint WHERE contype='f' AND conrelid = '\"Teams\"'::regclass LIMIT 1")
    c.execute('ALTER TABLE "Teams" DROP CONSTRAINT "' + c.fetchone()[0] + '"')


run("a trigger added on Postgres only", add_extra, expect=r"trigger trg_Extra: in Postgres only")
run("a trigger moved from BEFORE to AFTER", to_after, expect=r"trigger trg_Audit_NoUpdate: timing differs")


def reword(c):
    # scoped to the schema under test: other schemas of the same database (earlier runs, the analytics schemas) hold a trigger of the same name, and an unscoped fetchone() picked one
    # of them at random (CI failed twice on a9c6268 and passed on a re-run of the same commit)
    c.execute("SELECT p.proname, p.prosrc FROM pg_proc p JOIN pg_trigger tg ON tg.tgfoid = p.oid JOIN pg_class r ON r.oid = tg.tgrelid "
              "WHERE tg.tgname = 't999_trg_Audit_NoUpdate' AND r.relnamespace = current_schema()::regnamespace AND p.pronamespace = current_schema()::regnamespace")
    name, src = c.fetchone()
    c.execute(f'CREATE OR REPLACE FUNCTION "{name}"() RETURNS trigger LANGUAGE plpgsql AS $f${src.replace("append-only", "append only")}$f$')


run("a rule's message reworded on Postgres", reword, expect=r"trigger trg_Audit_NoUpdate: messages differ")
run("an index dropped on Postgres", lambda c: c.execute('DROP INDEX "' + next(iter(sq["indexes"])) + '"'), expect=r"index .*: in SQLite only")
run("a column dropped on Postgres", lambda c: c.execute('ALTER TABLE "Holidays" DROP COLUMN "Name"'), expect=r"table Holidays: columns differ")
run("a foreign key dropped on Postgres", drop_fk, expect=r"table Teams: .* foreign keys")
print("Parity self-test: damage on the SQLite side is named")
damaged = {**sq, "triggers": {k: dict(v) for k, v in sq["triggers"].items()}}
damaged["triggers"]["trg_Audit_NoUpdate"]["messages"] = ["AuditEvents is append only"]
run("a message reworded on the SQLite side", sqlite_side=damaged, expect=r"trigger trg_Audit_NoUpdate: messages differ")
fewer = {**sq, "triggers": {k: v for k, v in sq["triggers"].items() if k != "trg_Audit_NoUpdate"}}
run("a trigger missing on the SQLite side", sqlite_side=fewer, expect=r"trigger trg_Audit_NoUpdate: in Postgres only")
print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
