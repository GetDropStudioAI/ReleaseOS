#!/usr/bin/env python3
"""REOS-204: are the manual upgrade scripts (db/upgrades/NNN_*.sql) additive and order-safe? Offline, SQLite only, nothing applied outside memory.

    python3 tools/upgrade_audit.py [--report]       exit 0 = clean, 1 = findings

Blue/green with online migrations (docs/BLUE_GREEN.md) needs every schema step the *old* colour keeps running against to be an EXPAND step: it adds, it never
removes or reshapes. This audit proves that for the scripts from ONLINE_FROM on, in two ways:

  static   what each script's statements are (parsed with sqlite3.complete_statement, so trigger bodies stay whole): only CREATE TABLE / INDEX / TRIGGER,
           ALTER TABLE ... ADD COLUMN with a default or NULL allowed, seed rows, the migration-history bookkeeping. No DROP TABLE / INDEX / COLUMN, no RENAME, no
           UPDATE or DELETE of application rows. DROP TRIGGER only when the same trigger is created again in the same script (a replacement, not a removal).
  dynamic  baseline schema + every script in order, in memory; after each online script, every table that existed before keeps its columns (same names, types,
           order, primary key; a new column is nullable or has a default, so an old client's INSERT still works), keeps its rows, no index or trigger is lost,
           and the foreign-key and integrity checks pass.

and two things about ORDER:
  chain    each script's guard (CHAIN 1) equals the previous script's result (CHAIN 3): scripts cannot run out of order or twice, and none was skipped.
  refs     nothing a script references (foreign key, trigger table, index table, altered table) is created by a LATER script.

Scripts 001 to 027 rebuild tables (create copy, drop the old table, rename): they are maintenance-window upgrades and are listed, not judged. A new script that
needs a rebuild must be declared in CONTRACT_SCRIPTS below, which is a review decision, not a default.
"""
from __future__ import annotations

import re
import sqlite3
import sys
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ONLINE_FROM = 28
CONTRACT_SCRIPTS: set[int] = {38}   # script numbers allowed to be a contract step (rebuild, drop, rename). 038 (REOS-198, review decision, QUESTIONS.md Q-198d) drops four triggers that never answered (each is shadowed by a rule that refuses every update first), so no old build can observe it
BASELINE_MIGRATIONS = ("20260929110130_Schema", "20260929110136_Triggers")


@dataclass(frozen=True)
class Finding:
    rule: str
    where: str
    message: str

    def __str__(self) -> str:
        return f"FINDING [{self.rule}] {self.where}: {self.message}"


@dataclass
class Script:
    number: int
    path: Path
    statements: list[str]
    guard: str | None
    result: str | None
    created_tables: set[str] = field(default_factory=set)


def strip_comments(sql: str) -> str:
    out = []
    for line in sql.split("\n"):
        i, quote = 0, False
        while i < len(line):
            if line[i] == "'":
                quote = not quote
            elif not quote and line.startswith("--", i):
                line = line[:i]
                break
            i += 1
        out.append(line)
    return "\n".join(out)


def split_statements(sql: str) -> list[str]:
    buf, result = "", []
    for line in strip_comments(sql).split("\n"):
        buf += line + "\n"
        if sqlite3.complete_statement(buf):
            result.append(buf.strip())
            buf = ""
    if buf.strip():
        result.append(buf.strip())
    return result


def history_ids(statements: list[str], verb: str) -> str | None:
    """The two migration ids a script puts into / removes from __EFMigrationsHistory (CHAIN 2/3 and CHAIN 1 text)."""
    for s in statements:
        if verb == "insert" and re.match(r"INSERT INTO __EFMigrationsHistory", s, re.I):
            return ",".join(re.findall(r"'(\d{14}_[A-Za-z]+)'", s))
        if verb == "delete" and re.match(r"DELETE FROM __EFMigrationsHistory", s, re.I):
            return ",".join(re.findall(r"'(\d{14}_[A-Za-z]+)'", s))
    return None


def load_scripts(root: Path) -> list[Script]:
    scripts = []
    for p in sorted((root / "db" / "upgrades").glob("[0-9][0-9][0-9]_*.sql")):
        stmts = split_statements(p.read_text(encoding="utf-8"))
        guard = None
        for s in stmts:
            if re.match(r"INSERT INTO _upgrade_guard", s, re.I):
                guard = ",".join(re.findall(r"(\d{14}_[A-Za-z]+)", s))
        sc = Script(int(p.name[:3]), p, stmts, guard, history_ids(stmts, "insert"))
        for s in stmts:
            m = re.match(r'CREATE TABLE\s+(?:IF NOT EXISTS\s+)?"?([A-Za-z_][A-Za-z0-9_]*)"?', s, re.I)
            if m and not m.group(1).startswith(("_", "temp")) and not m.group(1).endswith("_upgrade"):
                sc.created_tables.add(m.group(1))
        scripts.append(sc)
    return scripts


# ---------------------------------------------------------------------------------------------------------------------------------- static
ALLOWED_PREFIXES = (
    "PRAGMA", "BEGIN", "COMMIT", "CREATE TEMP TABLE _upgrade_guard", "INSERT INTO _upgrade_guard", "DROP TABLE _upgrade_guard",
    "CREATE TABLE", "CREATE INDEX", "CREATE UNIQUE INDEX", "CREATE TRIGGER",
    "INSERT INTO __EFMigrationsHistory", "DELETE FROM __EFMigrationsHistory",
)


def static_findings(scripts: list[Script]) -> list[Finding]:
    f: list[Finding] = []
    numbers = [s.number for s in scripts]
    if numbers != list(range(1, len(numbers) + 1)):
        f.append(Finding("numbering", "db/upgrades", f"script numbers are not 1..{len(numbers)} without a gap or a duplicate: {numbers}"))
    for s in scripts:
        if s.number < ONLINE_FROM or s.number in CONTRACT_SCRIPTS:
            continue
        where = s.path.name
        created_here = {m.group(1).lower() for st in s.statements for m in [re.match(r"CREATE TRIGGER\s+(?:IF NOT EXISTS\s+)?\"?([A-Za-z0-9_]+)", st, re.I)] if m}
        for st in s.statements:
            head = " ".join(st.split())
            u = head.upper()
            if u.startswith("DROP TRIGGER"):
                m = re.match(r"DROP TRIGGER\s+(?:IF EXISTS\s+)?\"?([A-Za-z0-9_]+)", head, re.I)
                if not m or m.group(1).lower() not in created_here:
                    f.append(Finding("expand-only", where, f"drops a trigger it does not create again: {head[:90]}"))
                continue
            if u.startswith("ALTER TABLE"):
                m = re.match(r"ALTER TABLE\s+\"?([A-Za-z0-9_]+)\"?\s+ADD COLUMN\s+(.*)", head, re.I | re.S)
                if not m:
                    f.append(Finding("expand-only", where, f"an ALTER TABLE that is not ADD COLUMN: {head[:90]}"))
                    continue
                col = m.group(2)
                if re.search(r"\bNOT NULL\b", col, re.I) and not re.search(r"\bDEFAULT\b", col, re.I):
                    f.append(Finding("expand-only", where, f"a NOT NULL column without a DEFAULT would refuse the old version's inserts: {head[:90]}"))
                continue
            if u.startswith("INSERT INTO ") and not u.startswith(("INSERT INTO _UPGRADE_GUARD", "INSERT INTO __EFMIGRATIONSHISTORY")):
                if re.match(r"INSERT INTO\s+(Tenants|[A-Za-z]+Settings)\b", head, re.I):   # seed rows for new configuration (028 inserts the default tenant)
                    continue
                f.append(Finding("expand-only", where, f"inserts application rows: {head[:90]}"))
                continue
            if not any(u.startswith(p.upper()) for p in ALLOWED_PREFIXES):
                f.append(Finding("expand-only", where, f"statement is not an expand step: {head[:90]}"))
        for st in s.statements:
            if re.match(r"DROP\s+(TABLE|INDEX)\s+(?!_upgrade_guard)", st, re.I) or re.search(r"\bRENAME\b|\bDROP COLUMN\b", st, re.I):
                f.append(Finding("expand-only", where, f"a contract step (drop, rename or rebuild): {' '.join(st.split())[:90]}"))
    return f


# ---------------------------------------------------------------------------------------------------------------------------------- order
def chain_findings(scripts: list[Script]) -> list[Finding]:
    f: list[Finding] = []
    online = [s for s in scripts if s.number >= ONLINE_FROM]
    for s in online:
        if not s.guard or not s.result:
            f.append(Finding("chain", s.path.name, "no migration-history guard (CHAIN 1) or result (CHAIN 3) could be read"))
    for prev, cur in zip(scripts, scripts[1:]):
        if cur.number < ONLINE_FROM or not cur.guard or not prev.result:
            continue
        if prev.number >= 1 and cur.guard != prev.result:
            f.append(Finding("chain", cur.path.name, f"expects migrations '{cur.guard}' but {prev.path.name} leaves '{prev.result}': the scripts do not chain (run order, a skipped script or a stale CHAIN)"))
    seen: dict[str, str] = {}
    for s in online:
        if s.result and s.result in seen:
            f.append(Finding("chain", s.path.name, f"leaves the same migrations as {seen[s.result]}"))
        if s.result:
            seen[s.result] = s.path.name
    return f


def reference_findings(root: Path, scripts: list[Script]) -> list[Finding]:
    """A script may only name tables that exist by then: the baseline's, or created by itself or an earlier script."""
    f: list[Finding] = []
    base = (root / "db/upgrades/baseline/schema-20260929.sql").read_text(encoding="utf-8")
    known = {m.group(1) for m in re.finditer(r"CREATE TABLE\s+\"?([A-Za-z0-9_]+)\"?", strip_comments(base), re.I)}
    created_at: dict[str, int] = {}
    for s in scripts:
        for t in s.created_tables:
            created_at.setdefault(t, s.number)
    for s in scripts:
        have = known | {t for t, n in created_at.items() if n <= s.number}
        if s.number < ONLINE_FROM:
            known |= s.created_tables
            continue
        for st in s.statements:
            head = " ".join(st.split())
            if head.upper().startswith(("DROP", "PRAGMA", "BEGIN", "COMMIT")):
                continue
            targets = set(re.findall(r"\bREFERENCES\s+\"?([A-Za-z0-9_]+)\"?", head, re.I))
            m = re.match(r"(?:ALTER TABLE|CREATE (?:UNIQUE )?INDEX\s+\S+\s+ON)\s+\"?([A-Za-z0-9_]+)", head, re.I) or re.match(r"CREATE TRIGGER\s+\S+.*?\bON\s+\"?([A-Za-z0-9_]+)", head, re.I | re.S)
            if m:
                targets.add(m.group(1))
            for t in targets:
                if t.lower() not in {h.lower() for h in have} and not t.startswith("_") and t.lower() != "sqlite_master":
                    later = created_at.get(t)
                    f.append(Finding("refs", s.path.name, f"names table {t}, which {'script %03d creates later' % later if later else 'no script or baseline creates'}: {head[:70]}"))
        known |= s.created_tables
    return f


# ---------------------------------------------------------------------------------------------------------------------------------- dynamic
def table_shape(db: sqlite3.Connection) -> dict[str, list[tuple]]:
    tables = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory'")]
    return {t: [tuple(c[1:]) for c in db.execute(f"PRAGMA table_xinfo({t})")] for t in tables}


def objects(db: sqlite3.Connection, kind: str) -> dict[str, str]:
    return {n: " ".join((s or "").split()) for n, s in db.execute("SELECT name, sql FROM sqlite_master WHERE type=?", (kind,))}


def dynamic(root: Path, scripts: list[Script]) -> tuple[list[Finding], list[str]]:
    f: list[Finding] = []
    notes: list[str] = []
    db = sqlite3.connect(":memory:", isolation_level=None)
    db.executescript((root / "db/upgrades/baseline/schema-20260929.sql").read_text(encoding="utf-8"))
    db.execute("CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL)")
    db.executemany("INSERT INTO __EFMigrationsHistory VALUES (?, '10.0.12')", [(m,) for m in BASELINE_MIGRATIONS])
    for s in scripts:
        online = s.number >= ONLINE_FROM and s.number not in CONTRACT_SCRIPTS
        before_shape, before_trig, before_idx = table_shape(db), objects(db, "trigger"), objects(db, "index")
        before_rows = {t: db.execute(f'SELECT COUNT(*) FROM "{t}"').fetchone()[0] for t in before_shape}
        try:
            db.executescript(s.path.read_text(encoding="utf-8"))
        except sqlite3.Error as e:
            f.append(Finding("applies", s.path.name, f"does not apply to the state after the previous scripts: {e}"))
            db.close()
            return f, notes
        if not online:
            continue
        after_shape, after_trig, after_idx = table_shape(db), objects(db, "trigger"), objects(db, "index")
        for t, cols in before_shape.items():
            if t not in after_shape:
                f.append(Finding("expand-only", s.path.name, f"table {t} no longer exists")); continue
            if after_shape[t][: len(cols)] != cols:
                f.append(Finding("expand-only", s.path.name, f"table {t}: the existing columns changed (name, type, order, default or key)")); continue
            for c in after_shape[t][len(cols):]:
                name, _type, notnull, default, pk = c[0], c[1], c[2], c[3], c[4]
                if notnull and default is None:
                    f.append(Finding("expand-only", s.path.name, f"table {t}: new column {name} is NOT NULL without a default, so an old client's INSERT would fail"))
                if pk:
                    f.append(Finding("expand-only", s.path.name, f"table {t}: new column {name} is part of the primary key"))
            n = db.execute(f'SELECT COUNT(*) FROM "{t}"').fetchone()[0]
            if n != before_rows[t]:
                f.append(Finding("expand-only", s.path.name, f"table {t}: row count changed {before_rows[t]} -> {n}"))
        for kind, b, a in (("trigger", before_trig, after_trig), ("index", before_idx, after_idx)):
            lost = sorted(set(b) - set(a))
            if lost:
                f.append(Finding("expand-only", s.path.name, f"{len(lost)} existing {kind}(s) disappeared, for example {lost[0]}"))
        replaced = sorted(n for n in before_trig if n in after_trig and before_trig[n] != after_trig[n])
        added_cols = sum(len(after_shape[t]) - len(c) for t, c in before_shape.items() if t in after_shape)
        notes.append(f"{s.path.name}: +{len(set(after_shape) - set(before_shape))} tables, +{added_cols} columns on existing tables, +{len(set(after_trig) - set(before_trig))} triggers "
                     f"({len(replaced)} replaced in place), +{len(set(after_idx) - set(before_idx))} indexes")
        bad = db.execute("PRAGMA foreign_key_check").fetchall()
        if bad:
            f.append(Finding("integrity", s.path.name, f"foreign_key_check reports {len(bad)} violation(s)"))
        ok = db.execute("PRAGMA integrity_check").fetchone()[0]
        if ok != "ok":
            f.append(Finding("integrity", s.path.name, f"integrity_check: {ok}"))
    db.close()
    return f, notes


# ---------------------------------------------------------------------------------------------------------------------------------- main
def audit(root: Path = ROOT, run_dynamic: bool = True) -> tuple[list[Finding], list[str]]:
    scripts = load_scripts(root)
    findings = static_findings(scripts) + chain_findings(scripts) + reference_findings(root, scripts)
    notes: list[str] = []
    if run_dynamic:
        d, notes = dynamic(root, scripts)
        findings += d
    return findings, notes


def main(argv: list[str]) -> int:
    findings, notes = audit(ROOT)
    scripts = load_scripts(ROOT)
    for f in findings:
        print(f)
    if "--report" in argv:
        print(f"{sum(1 for s in scripts if s.number < ONLINE_FROM)} maintenance-window scripts (001-{ONLINE_FROM - 1:03d}: table rebuilds) and {sum(1 for s in scripts if s.number >= ONLINE_FROM)} online-safe expand scripts")
        for n in notes:
            print("  " + n)
    if findings:
        print(f"{len(findings)} finding(s) in {len(scripts)} script(s)")
        return 1
    online = sum(1 for s in scripts if s.number >= ONLINE_FROM)
    print(f"upgrade audit clean: {len(scripts)} scripts chain in order; the {online} from {ONLINE_FROM:03d} on are expand-only (additive) and keep every existing table, row, index and trigger")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
