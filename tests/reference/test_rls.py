#!/usr/bin/env python3
"""Row-level security on Postgres (REOS-199, D45, D66; plan: docs/TENANCY.md). Opt-in like the rest of the Postgres track: needs psycopg2 and a Postgres 16 server (REOS_PG_DSN).

Builds the Postgres schema from db/schema.sql (tools/gen_pg_schema.py), applies the generated row-level-security policies (gen_pg_schema.rls_statements), then runs as two
roles that are NOT superusers and do not bypass RLS: an application role, and the role that owns the tables (FORCE ROW LEVEL SECURITY holds the owner to the policies too).
What it proves, with the application deliberately wrong (no WHERE clause naming the tenant anywhere):
  * every table of the schema has RLS enabled and forced;
  * a query that runs without a tenant context FAILS (SQLSTATE RE002), on a direct table, a child table, Users and Tenants, for the app role and for the owner;
  * with a tenant set, only that tenant's rows are visible, on every family (direct, child, chain, tenant), and a row of the other tenant cannot be read, updated or deleted by id;
  * a row cannot be written for another tenant, or moved to one, and a child cannot be added under another tenant's parent;
  * the tenant is the transaction's: after set_config(..., true) commits, the next query has none and fails again.
Exit 0 all passed, 1 a case failed, 2 Postgres could not be used.
"""
import os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "..", "tools"))
SCHEMA = os.path.join(HERE, "..", "..", "db", "schema.sql")
NOW = "2026-12-04T00:00:00Z"
passed = failed = 0


def case(ok, label, detail=""):
    global passed, failed
    passed += bool(ok)
    failed += (not ok)
    print(f"  {'PASS' if ok else 'FAIL'}  {label:<86} {detail}")


try:
    import psycopg2, dialect, gen_pg_schema
except ImportError as e:
    print(f"cannot run: {e}", file=sys.stderr)
    sys.exit(2)

try:
    backend = dialect.PostgresBackend()
    db = backend.connect(SCHEMA)
except Exception as e:                                   # noqa: a missing server is exit 2, not a failure of the rules
    print(f"cannot use Postgres: {e}", file=sys.stderr)
    sys.exit(2)
conn = db.conn
cur = conn.cursor()
cur.execute("SELECT current_schema()")
schema = cur.fetchone()[0]


def raw(sql, params=None):
    c = conn.cursor()
    c.execute(sql, params)
    return c


def attempt(sql, params=None):
    """(rows, None) or (None, pgcode): one statement, the error mapped to its SQLSTATE."""
    try:
        c = raw(sql, params)
        return (c.fetchall() if c.description else c.rowcount), None
    except psycopg2.Error as e:
        return None, e.pgcode


# --------------------------------------------------------------------------------------------------- the policies and the roles
for kind, name, sql in gen_pg_schema.rls_statements():
    raw(sql)
raw("""DO $$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'reos_rls_app') THEN CREATE ROLE reos_rls_app NOSUPERUSER NOBYPASSRLS; END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'reos_rls_owner') THEN CREATE ROLE reos_rls_owner NOSUPERUSER NOBYPASSRLS; END IF;
END $$""")
raw(f'GRANT USAGE ON SCHEMA "{schema}", public TO reos_rls_app, reos_rls_owner')
raw(f'GRANT ALL ON ALL TABLES IN SCHEMA "{schema}" TO reos_rls_app, reos_rls_owner')
raw(f'GRANT ALL ON ALL SEQUENCES IN SCHEMA "{schema}" TO reos_rls_app, reos_rls_owner')

print("Row-level security: a tenant never crosses, even when the application is wrong (REOS-199)")
try:
    gen_pg_schema.rls_plan(open(SCHEMA, encoding="utf-8").read() + "\nCREATE TABLE Mystery (Id TEXT PRIMARY KEY);\n")
    case(False, "a new table that is not classified for row-level security stops the generator")
except ValueError as e:
    case("Mystery" in str(e) and "not classified" in str(e), "a new table that is not classified for row-level security stops the generator", str(e)[:60])
cur.execute("SELECT count(*), count(*) FILTER (WHERE relrowsecurity AND relforcerowsecurity) FROM pg_class WHERE relnamespace = current_schema()::regnamespace AND relkind = 'r'")
tables, secured = cur.fetchone()
case(tables == 129 and secured == tables, "RLS is enabled and forced on every table of the schema", f"{secured} of {tables}")

# --------------------------------------------------------------------------------------------------- two tenants, rows in every family (as the superuser)
seed = [
    "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','%s')" % NOW,
    "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','%s','acme')" % NOW,
    "INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('ud','d@default.example','Default RTE','RTE')",
    "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme')",
    "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('default','ud','RTE','%s')" % NOW,
    "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wa','ua','RTE','%s','acme')" % NOW,
    "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('td','Default R1','2026-12-30','%s','%s')" % (NOW, NOW),
    "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('ta','Acme R1','2026-12-30','%s','%s','wa','acme')" % (NOW, NOW),
    "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,LastChangedByUserId) VALUES('gd','td','Readiness',1,3,'2026-12-27','ud','ud')",
    "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,LastChangedByUserId) VALUES('ga','ta','Readiness',1,3,'2026-12-27','ua','ua')",
    "INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('kd','gd','x','ud',1)",
    "INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('ka','ga','x','ua',1)",
    "INSERT INTO AuditEvents(OccurredAt,ActorUserId,EntityType,EntityId,Action,WorkspaceId,TenantId) VALUES('%s','ud','Train','td','Created','default','default')" % NOW,
    "INSERT INTO AuditEvents(OccurredAt,ActorUserId,EntityType,EntityId,Action,WorkspaceId,TenantId) VALUES('%s','ua','Train','ta','Created','wa','acme')" % NOW,
    "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('default',1,repeat('0',64),1,'%s')" % NOW,
    "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('wa',2,repeat('1',64),1,'%s')" % NOW,
]
for s in seed:
    db.execute(s)


def tenant(t, local=False):
    raw("SELECT set_config('app.tenant_id', %s, %s)", (t, local))


def count(table):
    rows, code = attempt(f'SELECT count(*) FROM "{table}"')
    return (rows[0][0], None) if code is None else (None, code)


SAMPLE = [("direct", "ReleaseTrains"), ("direct", "Users"), ("direct", "AuditEvents"), ("child", "StageGates"), ("child", "ChecklistTasks"), ("chain", "AuditChainHeads"), ("tenant", "Tenants")]
for role in ("reos_rls_app", "reos_rls_owner"):
    if role == "reos_rls_owner":
        for _, t in SAMPLE:
            raw(f'ALTER TABLE "{t}" OWNER TO reos_rls_owner')
    raw(f"SET ROLE {role}")
    raw("RESET app.tenant_id")
    who = "the application role" if role == "reos_rls_app" else "the table owner (FORCE ROW LEVEL SECURITY)"
    for family, t in SAMPLE:
        n, code = count(t)
        case(code == "RE002", f"{who}: a query with no tenant context fails: {family} table {t}", f"sqlstate {code}")
    tenant("acme")
    got = {t: count(t)[0] for _, t in SAMPLE}
    case(got == {"ReleaseTrains": 1, "Users": 1, "AuditEvents": 1, "StageGates": 1, "ChecklistTasks": 1, "AuditChainHeads": 1, "Tenants": 1}, f"{who}: tenant acme sees only its own rows in every family", str(got))
    tenant("default")
    got = {t: count(t)[0] for _, t in SAMPLE}
    case(got == {"ReleaseTrains": 1, "Users": 1, "AuditEvents": 1, "StageGates": 1, "ChecklistTasks": 1, "AuditChainHeads": 1, "Tenants": 1}, f"{who}: tenant default sees only its own rows in every family", str(got))
    raw("RESET ROLE")
    if role == "reos_rls_owner":
        for _, t in SAMPLE:
            raw(f'ALTER TABLE "{t}" OWNER TO CURRENT_USER')

# --------------------------------------------------------------------------------------------------- the application, wrong on purpose
raw("SET ROLE reos_rls_app")
tenant("acme")
rows, code = attempt('SELECT "Id" FROM "ReleaseTrains" WHERE "Id" = %s', ("td",))
case(code is None and rows == [], "acme reads the default tenant's release by its id: nothing", str(rows))
rows, code = attempt('SELECT "Id" FROM "StageGates" WHERE "Id" = %s', ("gd",))
case(code is None and rows == [], "acme reads a gate of the default tenant's release by its id: nothing", str(rows))
rows, code = attempt('UPDATE "ReleaseTrains" SET "Title" = %s WHERE "Id" = %s', ("hijacked", "td"))
case(code is None and rows == 0, "acme updates the default tenant's release by its id: no row is touched", f"{rows}")
rows, code = attempt('DELETE FROM "ReleaseTrains" WHERE "Id" = %s', ("td",))
case(code is None and rows == 0, "acme deletes the default tenant's release by its id: no row is touched", f"{rows}")
rows, code = attempt('UPDATE "StageGates" SET "GateName" = %s WHERE "Id" = %s', ("hijacked", "gd"))
case(code is None and rows == 0, "acme updates a gate of the default tenant's release: no row is touched", f"{rows}")
_, code = attempt('INSERT INTO "ReleaseTrains"("Id","Title","TargetReleaseDate","CreatedAt","UpdatedAt","TenantId") VALUES (%s,%s,%s,%s,%s,%s)', ("tx", "x", "2026-12-30", NOW, NOW, "default"))
case(code == "42501", "acme writes a release stamped with the default tenant: refused by the policy", f"sqlstate {code}")
_, code = attempt('INSERT INTO "ReleaseTrains"("Id","Title","TargetReleaseDate","CreatedAt","UpdatedAt","TenantId") VALUES (%s,%s,%s,%s,%s,%s)', ("tx", "x", "2026-12-30", NOW, NOW, "acme"))
case(code == "42501", "acme writes a release stamped acme into the default tenant's workspace: refused by the policy (the workspace is not acme's)", f"sqlstate {code}")
_, code = attempt('INSERT INTO "WorkspaceMembers"("WorkspaceId","UserId","Role","AddedAt","TenantId") VALUES (%s,%s,%s,%s,%s)', ("wa", "ud", "RTE", NOW, "acme"))
case(code == "42501", "acme adds a person of the default tenant to its workspace: refused by the policy", f"sqlstate {code}")
_, code = attempt('INSERT INTO "ReleaseTrains"("Id","Title","TargetReleaseDate","CreatedAt","UpdatedAt","WorkspaceId","TenantId") VALUES (%s,%s,%s,%s,%s,%s,%s)', ("tx", "x", "2026-12-30", NOW, NOW, "wa", "acme"))
case(code is None, "acme writes a release in its own workspace, stamped acme: allowed", f"sqlstate {code}")
raw('DELETE FROM "ReleaseTrains" WHERE "Id" = %s', ("tx",))
_, code = attempt('INSERT INTO "StageGates"("Id","ReleaseTrainId","GateName","SequenceOrder","OffsetDays","DueOn","OwnerUserId") VALUES (%s,%s,%s,%s,%s,%s,%s)', ("gx", "td", "x", 9, 1, "2026-12-27", "ud"))
case(code == "42501", "acme adds a gate under the default tenant's release: refused by the child policy", f"sqlstate {code}")
_, code = attempt('UPDATE "ReleaseTrains" SET "TenantId" = %s WHERE "Id" = %s', ("default", "ta"))
case(code in ("42501", "RE001"), "acme moves its own release to the default tenant: refused (by the move rule, or by the policy behind it)", f"sqlstate {code}")
_, code = attempt('UPDATE "Users" SET "TenantId" = %s WHERE "Id" = %s', ("default", "ua"))
case(code in ("42501", "RE001"), "acme moves its own person to the default tenant: refused (by the move rule, or by the policy behind it)", f"sqlstate {code}")
_, code = attempt('INSERT INTO "Tenants"("Id","Name","Slug","CreatedAt") VALUES (%s,%s,%s,%s)', ("t9", "X", "t9", NOW))
case(code == "42501", "a tenant cannot create or edit tenants: only the host does", f"sqlstate {code}")
rows, code = attempt('SELECT "Id" FROM "Workspaces"')
case(code is None and rows == [("wa",)], "acme sees its workspace and no other", str(rows))
raw("RESET ROLE")
raw("RESET app.tenant_id")

# --------------------------------------------------------------------------------------------------- the tenant is the transaction's
conn.autocommit = False
raw("SET ROLE reos_rls_app")
raw("SELECT set_config('app.tenant_id', 'acme', true)")
n, code = count("Workspaces")
case(code is None and n == 1, "inside the transaction that set it, the tenant applies", f"{n}")
conn.commit()
n, code = count("Workspaces")
case(code == "RE002", "after the transaction ends the tenant is gone and the next query fails", f"sqlstate {code}")
conn.rollback()
conn.autocommit = True
raw("RESET ROLE")

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
