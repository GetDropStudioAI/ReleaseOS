"""Manual upgrade scripts (db/upgrades/NNN_*.sql, Q-SEC-B8m): a database built from the baseline schema, with data in it, and upgraded with every script
in order must end with exactly db/schema.sql's tables, columns, CHECKs, indexes and triggers, keep its rows, and pass the foreign-key and integrity checks.
The EF side (the app's startup migration is a no-op afterwards) is UpgradeScriptTests in ReleaseMgmt.Infrastructure.Tests."""
import pathlib, re, sqlite3, sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
BASELINE = ROOT / "db/upgrades/baseline/schema-20260929.sql"
SCRIPTS = sorted((ROOT / "db/upgrades").glob("[0-9][0-9][0-9]_*.sql"))
OLD_MIGRATIONS = ("20260929110130_Schema", "20260929110136_Triggers")
# Tables a script cannot convert because the change needs the app's key ring: the app converts them at its next start (002: WebhookDestinations,
# WebhookUrlProtectionUpgrade). Here they must still be in the shape the app expects to convert; UpgradePathTests boots the app and checks the end result.
APP_CONVERTED = {"WebhookDestinations": "Url"}


def normalise(sql):
    sql = re.sub(r"--[^\n]*", "", sql or "")
    sql = re.sub(r"\s+", " ", sql).strip()
    sql = re.sub(r" ?([(),]) ?", r"\1", sql)   # ALTER TABLE ... ADD COLUMN writes "\n, col)" where a fresh CREATE has ",\n    col\n)"
    return re.sub(r'^(CREATE TABLE) "([A-Za-z_]+)"', r"\1 \2", sql)   # ALTER TABLE ... RENAME quotes the new name


def shape(db):
    rows = db.execute("SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY type, name")
    return {(t, n): (tbl, normalise(s)) for t, n, tbl, s in rows if tbl not in APP_CONVERTED}


def columns(db):
    tables = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory'")]
    return {t: [tuple(c[1:]) for c in db.execute(f"PRAGMA table_xinfo({t})")] for t in tables if t not in APP_CONVERTED}


def baseline_db():
    db = sqlite3.connect(":memory:", isolation_level=None)
    db.executescript(BASELINE.read_text())
    db.execute("CREATE TABLE __EFMigrationsHistory (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL)")
    db.executemany("INSERT INTO __EFMigrationsHistory VALUES (?, '10.0.12')", [(m,) for m in OLD_MIGRATIONS])
    db.execute("PRAGMA foreign_keys=ON")
    db.execute("INSERT INTO Users (Id, Email, DisplayName, Role, Handle) VALUES ('u1', 'gov@corp.example', 'Gov', 'GovernanceOfficer', 'gov')")
    db.execute("INSERT INTO Users (Id, Email, DisplayName, Role, IsActive, Version) VALUES ('u2', 'old@corp.example', 'Old', 'Viewer', 0, 4)")
    db.execute("INSERT INTO IcsTokens (Id, UserId, TokenSha256, CreatedAt) VALUES ('t1', 'u1', printf('%064d', 0), '2026-09-01T00:00:00Z')")
    db.executescript("""
        INSERT INTO Teams (Id, Handle, Name, Version) VALUES ('tm1', 'ops', 'Ops', 3);
        INSERT INTO Holidays (Day, Name) VALUES ('2026-12-25', 'Christmas');
        INSERT INTO TrainTemplates (Id, Name, Status, ApprovedByUserId, ApprovedAt) VALUES ('tp1', 'Monthly', 'Approved', 'u1', '2026-09-01T00:00:00Z');
        INSERT INTO CommTemplateLibrary (Id, TemplateType, Name, Audience, SubjectLine, MarkdownBody) VALUES ('lib1', 'Tminus28', 'T-28', 'All', 's', 'b');
        INSERT INTO ConnectorState (SourceSystem, BaseUrl, ConsecutiveFailures) VALUES ('Jira', 'https://jira.example', 2);
        INSERT INTO ReleaseTrains (Id, Title, TemplateId, TargetReleaseDate, CreatedAt, UpdatedAt) VALUES ('r1', 'R26.10', 'tp1', '2026-10-30', '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z');
        INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt) VALUES ('r2', 'R26.11', '2026-11-30', '2026-09-02T00:00:00Z', '2026-09-02T00:00:00Z');
        INSERT INTO StageGates (Id, ReleaseTrainId, GateName, SequenceOrder, OffsetDays, DueOn, OwnerTeamId) VALUES ('g1', 'r1', 'CAB', 1, 2, '2026-10-28', 'tm1');
        INSERT INTO FreezeWindows (Id, Name, StartsAt, EndsAt, CreatedByUserId) VALUES ('f1', 'Year end', '2026-12-20T00:00:00Z', '2027-01-02T00:00:00Z', 'u1');
        INSERT INTO AuditEvents (OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action) VALUES ('2026-09-01T00:00:00Z', 'u1', 'r1', 'Train', 'r1', 'Created');
        INSERT INTO SyncAlerts (Id, SourceSystem, Kind, Fingerprint, ErrorMessage, FirstOccurredAt, LastOccurredAt, OccurrenceCount, Version) VALUES ('sa1', 'Jira', 'Stalled', 'fp-old', 'Jira has not answered', '2026-09-01T00:00:00Z', '2026-09-02T00:00:00Z', 3, 2);
    """)
    return db


failures = []


def check(cond, label):
    print(("ok   " if cond else "FAIL ") + label)
    if not cond: failures.append(label)


expected = sqlite3.connect(":memory:")
expected.executescript((ROOT / "db/schema.sql").read_text())

db = baseline_db()
for s in SCRIPTS:
    db.executescript(s.read_text())
check(shape(db) == shape(expected), "upgraded database has exactly db/schema.sql's tables, indexes and triggers (normalised SQL)")
for k in sorted(set(shape(db)) ^ set(shape(expected))): print("     differs:", k)
for k in sorted(k for k in set(shape(db)) & set(shape(expected)) if shape(db)[k] != shape(expected)[k]): print("     differs:", k)
for t, legacy in APP_CONVERTED.items():
    check(legacy in [c[1] for c in db.execute(f"PRAGMA table_xinfo({t})")], f"{t} left in the shape the app converts at start (has {legacy})")
check(columns(db) == columns(expected), "every table has the same columns, in the same order, with the same types and defaults")
check(db.execute("SELECT Id, Email, Role, Handle, IsActive, Version, IdpIssuer, IdpSubject FROM Users ORDER BY Id").fetchall()
      == [("u1", "gov@corp.example", "GovernanceOfficer", "gov", 1, 1, None, None), ("u2", "old@corp.example", "Viewer", None, 0, 4, None, None)],
      "existing users kept, unbound")
check(db.execute("SELECT UserId FROM IcsTokens").fetchall() == [("u1",)], "rows that reference Users kept")
# Upgrade 004 (REOS-104): every existing row is in the default workspace, every user a member of it with their role, and the rebuilt tables keep their rows
roots = ["Teams", "Holidays", "TrainTemplates", "CommTemplateLibrary", "ConnectorState", "ReleaseTrains", "FreezeWindows", "IcsTokens", "AuditEvents"]
check(all(db.execute(f"SELECT count(*) = sum(WorkspaceId = 'default') AND count(*) > 0 FROM {t}").fetchone()[0] for t in roots),
      "every existing root row is in the default workspace")
check(db.execute("SELECT UserId, Role FROM WorkspaceMembers WHERE WorkspaceId = 'default' ORDER BY UserId").fetchall()
      == [("u1", "GovernanceOfficer"), ("u2", "Viewer")], "every existing user is a member of the default workspace with their role (inactive ones too)")
check(db.execute("SELECT Handle, Version FROM Teams").fetchall() == [("ops", 3)]
      and db.execute("SELECT BaseUrl, ConsecutiveFailures FROM ConnectorState").fetchall() == [("https://jira.example", 2)]
      and db.execute("SELECT Status, ApprovedByUserId FROM TrainTemplates").fetchall() == [("Approved", "u1")],
      "rebuilt tables keep their rows and values")
check(db.execute("SELECT OwnerTeamId FROM StageGates WHERE Id = 'g1'").fetchall() == [("tm1",)] and
      db.execute("SELECT TemplateId FROM ReleaseTrains WHERE Id = 'r1'").fetchall() == [("tp1",)], "references to rebuilt tables kept")
try:
    db.execute("INSERT INTO Teams (Id, Handle, Name, WorkspaceId) VALUES ('tm9', 'ops', 'Ops', 'nowhere')")
    check(False, "foreign keys enforced again after the upgrade (unknown workspace refused)")
except sqlite3.IntegrityError as e:
    check("FOREIGN KEY" in str(e), "foreign keys enforced again after the upgrade (unknown workspace refused)")
try:
    db.execute("UPDATE ReleaseTrains SET WorkspaceId = 'nowhere' WHERE Id = 'r1'")
    check(False, "workspace boundary triggers active after the upgrade")
except sqlite3.IntegrityError as e:
    check("cannot move to another workspace" in str(e), "workspace boundary triggers active after the upgrade")
check(db.execute("PRAGMA foreign_key_check").fetchall() == [], "foreign_key_check clean")
check(db.execute("PRAGMA integrity_check").fetchone()[0] == "ok", "integrity_check ok")
check(db.execute("PRAGMA legacy_alter_table").fetchone()[0] == 0 and db.execute("PRAGMA foreign_keys").fetchone()[0] == 1, "pragmas restored")
names = [r[0] for r in db.execute("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY 1")]
check(not any(m in names for m in OLD_MIGRATIONS) and len(names) == 2, f"migration history moved to the current migrations ({names})")
try:
    db.execute("UPDATE Users SET IdpIssuer = 'https://idp/' WHERE Id = 'u1'")
    check(False, "CHECK: issuer without subject refused")
except sqlite3.IntegrityError:
    check(True, "CHECK: issuer without subject refused")
try:   # a trigger that reads Users still works after the rebuild (certification needs a Governance Officer)
    db.execute("SELECT Role FROM Users WHERE Id='u1'").fetchone()
    check(True, "Users readable after rebuild")
except sqlite3.Error as e:
    check(False, f"Users readable after rebuild: {e}")

# Upgrade 005 (REOS-105): a user left without a membership after 004 (a raw-SQL import) keeps their role in the default workspace, and the role
# triggers read the membership role from then on
mid = baseline_db()
for s in SCRIPTS:
    if s.name.startswith("005_"):
        mid.execute("INSERT INTO Users (Id, Email, DisplayName, Role) VALUES ('u3', 'late@corp.example', 'Late', 'GovernanceOfficer')")
    mid.executescript(s.read_text())
check(mid.execute("SELECT Role FROM WorkspaceMembers WHERE WorkspaceId = 'default' AND UserId = 'u3'").fetchall() == [("GovernanceOfficer",)],
      "005: a user without a membership becomes a member of the default workspace with their role")
mid.execute("UPDATE WorkspaceMembers SET Role = 'Viewer' WHERE UserId = 'u1'")
mid.execute("INSERT INTO GateWaivers (Id, StageGateId, Reason, RequestedByUserId, RequestedAt) VALUES ('wv1', 'g1', 'Vendor slipped; accepted risk in writing', 'u3', '2026-09-01T00:00:00Z')")
try:
    mid.execute("UPDATE GateWaivers SET ApprovedByUserId = 'u1', ApprovedAt = '2026-09-01T00:00:00Z' WHERE Id = 'wv1'")
    check(False, "005: the waiver-approver trigger reads the membership role, not Users.Role")
except sqlite3.IntegrityError as e:
    check("approved by a Governance Officer" in str(e), "005: the waiver-approver trigger reads the membership role, not Users.Role")

# Upgrade 006 (REOS-107/109/110): existing releases get keys in creation order, the counter points past them, nothing else about them changes
check(db.execute("SELECT Id, ReleaseKey, OwnerUserId, OwnerTeamId, ReleaseBranch, OnCallUserId, OnCallTeamId, ReleaseTypeId FROM ReleaseTrains ORDER BY CreatedAt").fetchall()
      == [("r1", "RLS-1", None, None, None, None, None, None), ("r2", "RLS-2", None, None, None, None, None, None)], "006: existing releases get keys RLS-1, RLS-2 in creation order")
check(db.execute("SELECT KeyPrefix, NextKeyNumber FROM Workspaces WHERE Id = 'default'").fetchall() == [("RLS", 3)], "006: the workspace counter points past the last key")
db.execute("INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt) VALUES ('r3', 'R26.12', '2026-12-15', '2026-09-03T00:00:00Z', '2026-09-03T00:00:00Z')")
check(db.execute("SELECT ReleaseKey FROM ReleaseTrains WHERE Id = 'r3'").fetchall() == [("RLS-3",)], "006: a release inserted afterwards takes the next key")
try:
    db.execute("UPDATE ReleaseTrains SET ReleaseKey = 'RLS-9' WHERE Id = 'r1'")
    check(False, "006: a key never changes")
except sqlite3.IntegrityError as e:
    check("never changes" in str(e), "006: a key never changes")
check(db.execute("SELECT count(*) FROM Environments").fetchone() == (0,) and db.execute("SELECT count(*) FROM Deployments").fetchone() == (0,), "006: the new tables start empty")
try:
    db.execute("INSERT INTO Environments (Id, Name, Kind, CreatedAt, WorkspaceId) VALUES ('e1', 'Staging', 'Staging', '2026-09-01T00:00:00Z', 'nowhere')")
    check(False, "006: the new tables' foreign keys are enforced")
except sqlite3.IntegrityError as e:
    check("FOREIGN KEY" in str(e), "006: the new tables' foreign keys are enforced")

# Upgrade 007 (REOS-111 to 114): existing audit rows are untouched and unsealed, the rebuilt alert table keeps its rows and takes the new sources, the new tables start empty
check(db.execute("SELECT count(*), count(Hash), count(PrevHash) FROM AuditEvents WHERE EntityId = 'r1' AND Action = 'Created'").fetchone() == (1, 0, 0), "007: existing audit rows keep their content and are not sealed yet")
check(db.execute("SELECT Id, SourceSystem, Kind, OccurrenceCount, Version, WorkspaceId FROM SyncAlerts").fetchall() == [("sa1", "Jira", "Stalled", 3, 2, "default")], "007: the rebuilt alert table keeps its rows")
db.execute("INSERT INTO SyncAlerts (Id, SourceSystem, Kind, Fingerprint, ErrorMessage, FirstOccurredAt, LastOccurredAt) VALUES ('sa2', 'Deployment', 'ControlFailed', 'fp-new', 'x', '2026-09-03T00:00:00Z', '2026-09-03T00:00:00Z')")
try:
    db.execute("INSERT INTO SyncAlerts (Id, SourceSystem, Kind, Fingerprint, ErrorMessage, FirstOccurredAt, LastOccurredAt) VALUES ('sa3', 'Jira', 'Stalled', 'fp-old', 'again', '2026-09-03T00:00:00Z', '2026-09-03T00:00:00Z')")
    check(False, "007: the open-alert fingerprint is still unique")
except sqlite3.IntegrityError as e:
    check("UNIQUE" in str(e), "007: the open-alert fingerprint is still unique")
check(all(db.execute(f"SELECT count(*) FROM {t}").fetchone() == (0,) for t in ("MetricSamples", "MetricRollups", "ThresholdBreaches", "DeploymentControlActions", "ApprovalPolicies",
      "ApprovalPolicyRequirements", "Approvals", "ApprovalDecisions", "AuditChainHeads")), "007: the new tables start empty")
db.execute("UPDATE AuditEvents SET PrevHash = printf('%064d', 0), Hash = printf('%064d', 1) WHERE EntityId = 'r1' AND Action = 'Created'")
try:
    db.execute("UPDATE AuditEvents SET Action = 'Edited' WHERE EntityId = 'r1'")
    check(False, "007: a sealed audit row stays append-only")
except sqlite3.IntegrityError as e:
    check("append-only" in str(e), "007: a sealed audit row stays append-only")
db.execute("INSERT INTO RunbookRuns (Id, ReleaseTrainId, Mode, StartedAt, StartedByUserId) VALUES ('run1', 'r1', 'Rehearsal', '2026-09-03T00:00:00Z', 'u1')")
check(db.execute("SELECT PausedAt, PausedByUserId, PauseReason FROM RunbookRuns WHERE Id = 'run1'").fetchone() == (None, None, None), "007: a run starts unpaused")

# Upgrade 008 (REOS-116): the Beta type is flagged, nothing else about existing types and releases changes, the new rules are live
t8 = baseline_db()
for s in SCRIPTS:
    if s.name.startswith("008_"):
        t8.execute("INSERT INTO ReleaseTypes (Id, Name, SortOrder) VALUES ('tyb', 'beta', 10), ('tyc', 'CERT', 20), ('typ', 'Production', 40)")
        t8.execute("UPDATE ReleaseTrains SET ReleaseTypeId = 'tyb' WHERE Id = 'r1'")
    t8.executescript(s.read_text())
check(t8.execute("SELECT Id, IsBeta FROM ReleaseTypes ORDER BY Id").fetchall() == [("tyb", 1), ("tyc", 0), ("typ", 0)], "008: the type called Beta (any case) is a Beta type, the others are not")
check(t8.execute("SELECT Id, ReleaseTypeId, BetaNumber FROM ReleaseTrains ORDER BY Id").fetchall() == [("r1", "tyb", None), ("r2", None, None)], "008: existing releases keep their type and have no number")
check(t8.execute("UPDATE ReleaseTrains SET Title = 'R26.10b' WHERE Id = 'r1'").rowcount == 1, "008: a Beta release without a number can be edited in other fields")
check(t8.execute("UPDATE ReleaseTrains SET Title = 'R26.11b' WHERE Id = 'r2'").rowcount == 1, "008: a release without a type can be edited in other fields")
for sql, want, label in [
    ("INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt) VALUES ('r9', 'x', '2026-12-01', '2026-09-03T00:00:00Z', '2026-09-03T00:00:00Z')", "needs a release type", "008: a new release without a type is refused once the workspace has types"),
    ("UPDATE ReleaseTrains SET BetaNumber = 2 WHERE Id = 'r2'", "Only a Beta release carries a Beta number", "008: a number on a release that is not a Beta is refused"),
    ("UPDATE ReleaseTypes SET IsBeta = 1 WHERE Id = 'tyc'", None, "008: a type no release uses can become a Beta type"),
]:
    try:
        t8.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
t8.execute("UPDATE ReleaseTrains SET ReleaseTypeId = 'typ' WHERE Id = 'r2'")
check(t8.execute("SELECT ReleaseTypeId FROM ReleaseTrains WHERE Id = 'r2'").fetchone() == ("typ",), "008: a release without a type can be given one")

# Upgrade 010 (REOS-117, RT2): existing releases stay out of versions and keep every column, the new table starts empty, the new rules are live
t10 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "028":   # 028 adds a column to every root table: this check is about 010, so 028 is left out
        continue
    if s.name.startswith("010_"):
        t10.execute("INSERT INTO ReleaseTypes (Id, Name, SortOrder, IsBeta) VALUES ('tyc', 'CERT', 20, 0), ('typ', 'Production', 40, 0)")
        t10.execute("UPDATE ReleaseTrains SET ReleaseTypeId = 'tyc' WHERE Id = 'r1'")
        t10.execute("UPDATE ReleaseTrains SET ReleaseTypeId = 'typ' WHERE Id = 'r2'")
        t10.execute("INSERT INTO Workspaces (Id, Name, Slug, CreatedAt) VALUES ('w2', 'EU', 'eu', '2026-09-01T00:00:00Z')")
        before10 = t10.execute("SELECT * FROM ReleaseTrains ORDER BY Id").fetchall()
    t10.executescript(s.read_text())
after10 = t10.execute("SELECT * FROM ReleaseTrains ORDER BY Id").fetchall()
check([r[:-1] for r in after10] == before10 and all(r[-1] is None for r in after10), "010: existing releases keep every column and are in no version")
check(t10.execute("SELECT COUNT(*) FROM ReleaseVersions").fetchone() == (0,), "010: the new table starts empty")
for sql, want, label in [
    ("INSERT INTO ReleaseVersions (Id, Name, CreatedAt) VALUES ('v1', 'Orion 5.2', '2026-09-03T00:00:00Z')", None, "010: a version can be created"),
    ("INSERT INTO ReleaseVersions (Id, Name, CreatedAt, WorkspaceId) VALUES ('v2', 'Orion 5.2', '2026-09-03T00:00:00Z', 'w2')", None, "010: the same version name in another workspace"),
    ("INSERT INTO ReleaseVersions (Id, Name, CreatedAt) VALUES ('v3', 'orion 5.2', '2026-09-03T00:00:00Z')", "UNIQUE", "010: a version name twice in a workspace is refused"),
    ("UPDATE ReleaseTrains SET ReleaseVersionId = 'v2' WHERE Id = 'r1'", "version belongs to another workspace", "010: a release linked to another workspace's version is refused"),
    ("UPDATE ReleaseTrains SET ReleaseVersionId = 'v1' WHERE Id = 'r1'", None, "010: a release can be linked to a version"),
    ("UPDATE ReleaseTrains SET ReleaseTypeId = 'typ' WHERE Id = 'r1'", None, "010: a linked release can change type to a free place"),
    ("UPDATE ReleaseTrains SET ReleaseVersionId = 'v1' WHERE Id = 'r2'", "UNIQUE", "010: two live releases of one type in a version are refused"),
    ("UPDATE ReleaseVersions SET WorkspaceId = 'w2' WHERE Id = 'v1'", "cannot move to another workspace", "010: a version cannot move to another workspace"),
]:
    try:
        t10.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 009 (REOS-118): the rebuilt ImportJobs keeps its rows and takes the Clients kind, Clients starts empty, the new rules are live
t9 = baseline_db()
for s in SCRIPTS:
    if s.name.startswith("009_"):
        t9.execute("INSERT INTO ImportJobs (Id, Kind, FileName, Sha256, RowCount, Status, UploadedByUserId, CreatedAt) VALUES ('ij1', 'Teams', 't.csv', 'ab', 3, 'Previewed', 'u1', '2026-09-03T00:00:00Z')")
        t9.execute("INSERT INTO Environments (Id, Name, Kind, CreatedAt) VALUES ('envc', 'CERT', 'Staging', '2026-09-03T00:00:00Z')")
    t9.executescript(s.read_text())
check(t9.execute("SELECT Id, Kind, RowCount, Status, WorkspaceId FROM ImportJobs").fetchall() == [("ij1", "Teams", 3, "Previewed", "default")], "009: import jobs kept by the rebuild")
check(t9.execute("SELECT COUNT(*) FROM Clients").fetchone() == (0,), "009: the client list starts empty")
check(t9.execute("INSERT INTO ImportJobs (Id, Kind, FileName, Sha256, RowCount, Status, UploadedByUserId, CreatedAt) VALUES ('ij2', 'Clients', 'c.csv', 'cd', 1, 'Previewed', 'u1', '2026-09-04T00:00:00Z')").rowcount == 1, "009: a Clients import job is accepted")
for sql, want, label in [
    ("INSERT INTO Clients (Id, Name, Segment, CreatedAt) VALUES ('c1', 'Acme', 'Standard', '2026-09-04T00:00:00Z')", None, "009: a Standard client"),
    ("INSERT INTO Clients (Id, Name, Segment, CertEnvironmentId, CreatedAt) VALUES ('c2', 'Globex', 'OnDemand', 'envc', '2026-09-04T00:00:00Z')", None, "009: an On-Demand client with its CERT environment"),
    ("INSERT INTO Clients (Id, Name, Segment, CertEnvironmentId, CreatedAt) VALUES ('c3', 'Initech', 'Standard', 'envc', '2026-09-04T00:00:00Z')", "Only an On-Demand client has a CERT environment", "009: a Standard client with a CERT environment is refused"),
    ("INSERT INTO Clients (Id, Name, Segment, CreatedAt) VALUES ('c4', 'Hooli', 'OnDemand', '2026-09-04T00:00:00Z')", "needs a CERT environment", "009: an On-Demand client without one is refused"),
]:
    try:
        t9.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 011 (REOS-119): ReleaseClientDates starts empty, clients and releases are kept, the new rules are live
t11 = baseline_db()
for s in SCRIPTS:
    if s.name.startswith("011_"):
        t11.execute("INSERT INTO Environments (Id, Name, Kind, CreatedAt) VALUES ('envc', 'CERT', 'Staging', '2026-09-03T00:00:00Z')")
        t11.execute("INSERT INTO Clients (Id, Name, Segment, CertEnvironmentId, CreatedAt) VALUES ('c2', 'Globex', 'OnDemand', 'envc', '2026-09-04T00:00:00Z')")
        t11.execute("INSERT INTO Clients (Id, Name, Segment, CreatedAt) VALUES ('c1', 'Acme', 'Standard', '2026-09-04T00:00:00Z')")
    t11.executescript(s.read_text())
check(t11.execute("SELECT COUNT(*) FROM ReleaseClientDates").fetchone() == (0,), "011: no client date is made by the script")
check(t11.execute("SELECT Id, Segment, WorkspaceId FROM Clients ORDER BY Id").fetchall() == [("c1", "Standard", "default"), ("c2", "OnDemand", "default")], "011: clients kept")
check(t11.execute("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'trg_ClientDate_%'").fetchone() == (2,), "011: the client date rules are in place")
CD = "INSERT INTO ReleaseClientDates (Id, ReleaseTrainId, ClientId, OfferedDate, CreatedAt) VALUES (?, 'r1', ?, '2026-11-06', '2026-09-04T00:00:00Z')"
for params, want, label in [
    (("d1", "c2"), None, "011: an On-Demand client's offered date"),
    (("d2", "c1"), "Only an On-Demand client has its own date", "011: a Standard client's own date is refused"),
    (("d3", "c2"), "UNIQUE", "011: a second row for the same release and client is refused"),
]:
    try:
        t11.execute(CD, params); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 012 (REOS-122): TrainTemplates is rebuilt with its rows, the new template tables start empty, no gate is locked, the new rules are live
t12 = baseline_db()
for s in SCRIPTS:
    if s.name.startswith("012_"):
        t12.executescript("""
            INSERT INTO TemplateGates (Id, TemplateId, GateName, GateClass, SequenceOrder, OffsetDays, RequiredBeforeStatus) VALUES ('tg1', 'tp1', 'Compliance Sign-off', 'Compliance', 1, 2, 'Executing');
            INSERT INTO StageGates (Id, ReleaseTrainId, GateName, GateClass, SequenceOrder, OffsetDays, DueOn, OwnerUserId) VALUES ('g2', 'r1', 'Compliance Sign-off', 'Compliance', 2, 2, '2026-10-28', 'u1');
            INSERT INTO TrainMilestones (Id, ReleaseTrainId, Name, DueOn) VALUES ('m1', 'r1', 'Code complete', '2026-10-16');
        """)
    t12.executescript(s.read_text())
check(t12.execute("SELECT Id, Name, Status, ApprovedByUserId, VersionNo, CreatedByUserId, LastEditedByUserId, SupersedesTemplateId, WorkspaceId FROM TrainTemplates").fetchall()
      == [("tp1", "Monthly", "Approved", "u1", 1, None, None, None, "default")], "012: the template is kept, as version 1 with no recorded author")
check(t12.execute("SELECT TemplateId FROM ReleaseTrains WHERE Id = 'r1'").fetchone() == ("tp1",), "012: a release still points at its template")
check(t12.execute("SELECT COUNT(*) FROM TemplateGates").fetchone() == (1,), "012: the template's gates are kept by the rebuild")
check(t12.execute("SELECT COUNT(*) FROM TemplateTasks").fetchone() == (0,) and t12.execute("SELECT COUNT(*) FROM TemplateMilestones").fetchone() == (0,), "012: no template task or milestone is made by the script")
check(t12.execute("SELECT TemplateLocked FROM StageGates WHERE Id = 'g2'").fetchone() == (0,), "012: an existing gate is not locked")
check(t12.execute("SELECT OffsetDays FROM TrainMilestones WHERE Id = 'm1'").fetchone() == (None,), "012: an existing milestone keeps its fixed date")
check(t12.execute("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND (name LIKE 'trg_Template_%' OR name LIKE 'trg_Gate_TemplateLocked_%')").fetchone() == (5,), "012: the template governance rules are in place")
for sql, want, label in [
    ("INSERT INTO TrainTemplates (Id, Name, VersionNo, SupersedesTemplateId) VALUES ('tp2', 'Monthly', 2, 'tp1')", None, "012: a second version keeps the name"),
    ("INSERT INTO TrainTemplates (Id, Name, VersionNo) VALUES ('tp3', 'Monthly', 2)", "UNIQUE", "012: the same name and version twice is refused"),
    ("INSERT INTO TrainTemplates (Id, Name, Status, ApprovedByUserId, ApprovedAt, CreatedByUserId) VALUES ('tp4', 'Own', 'Approved', 'u1', '2026-09-01T00:00:00Z', 'u1')", "author of a template cannot approve it", "012: the author approving their own template is refused"),
    ("UPDATE StageGates SET GateClass = 'Standard' WHERE Id = 'g2'", None, "012: an unlocked Compliance gate can still be downgraded"),
    ("INSERT INTO TemplateMilestones (Id, TemplateId, Name, OffsetDays, SequenceOrder) VALUES ('tm1', 'tp1', 'Code complete', -14, 1)", None, "012: a template milestone"),
    ("INSERT INTO TemplateTasks (Id, TemplateId, TemplateGateId, TaskDescription, SequenceOrder) VALUES ('tk1', 'tp1', 'tg1', 'SOX evidence', 1)", None, "012: a template task"),
]:
    try:
        t12.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 013 (REOS-162, REOS-163): the two new tables start empty and their rules are live; nothing else changes
t13 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "028":   # 028 adds a column to every root table: this check is about 013, so 028 is left out
        continue
    if s.name.startswith("013_"):
        before13 = {k: v for k, v in shape(t13).items()}
        rows13 = {t: t13.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "TrainTemplates")}
    t13.executescript(s.read_text())
check(t13.execute("SELECT COUNT(*) FROM ApiTokens").fetchone() == (0,) and t13.execute("SELECT COUNT(*) FROM IdempotencyKeys").fetchone() == (0,), "013: no token and no idempotency key is made by the script")
check({t: t13.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows13} == rows13, "013: existing rows are untouched")
after13 = shape(t13)
check({k: v for k, v in after13.items() if k in before13} == before13, "013: no existing table, index or trigger changes")
check(t13.execute("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND (name LIKE 'trg_Ws_ApiTokens_%' OR name LIKE 'trg_Ws_IdempotencyKeys_%')").fetchone() == (4,), "013: the four workspace rules are in place")
t13.execute("INSERT INTO Users (Id, Email, DisplayName, Role) VALUES ('u3', 'out@corp.example', 'Outsider', 'Viewer')")   # a person in no workspace
for sql, want, label in [
    ("INSERT INTO ApiTokens (Id, Name, TokenPrefix, TokenSha256, Scopes, OwnerUserId, CreatedAt) VALUES ('a1', 'CI', 'rt_ab12', printf('%064d', 1), 'read,write', 'u1', '2026-09-01T00:00:00Z')", None, "013: a token for a member"),
    ("INSERT INTO ApiTokens (Id, Name, TokenPrefix, TokenSha256, Scopes, OwnerUserId, CreatedAt) VALUES ('a2', 'CI', 'rt_ab13', printf('%064d', 2), 'read', 'u3', '2026-09-01T00:00:00Z')", "not a member of this workspace", "013: a token owned by someone outside the workspace is refused"),
    ("INSERT INTO IdempotencyKeys (Id, ApiTokenId, KeyValue, RequestSha256, CreatedAt, ExpiresAt) VALUES ('i1', 'a1', 'k', printf('%064d', 1), '2026-09-01T00:00:00Z', '2026-09-02T00:00:00Z')", None, "013: an idempotency key"),
    ("INSERT INTO IdempotencyKeys (Id, ApiTokenId, KeyValue, RequestSha256, CreatedAt, ExpiresAt) VALUES ('i2', 'a1', 'k', printf('%064d', 2), '2026-09-01T00:00:00Z', '2026-09-02T00:00:00Z')", "UNIQUE", "013: the same key twice for one token is refused"),
]:
    try:
        t13.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 014 (REOS-174): WorkspaceModules is new and EMPTY (every module off), nothing else changes, and its rules are live
t14 = baseline_db()
for s in SCRIPTS:
    t14.executescript(s.read_text())
check(t14.execute("SELECT COUNT(*) FROM WorkspaceModules").fetchone() == (0,), "014: no module is enabled by the upgrade (the table starts empty)")
for sql, want, label in [
    ("INSERT INTO WorkspaceModules (WorkspaceId, ModuleKey, Enabled, EnabledByUserId, EnabledAt) VALUES ('default', 'cab', 1, 'u1', '2026-11-25T00:00:00Z')", None, "014: a module can be enabled by a person"),
    ("INSERT INTO WorkspaceModules (WorkspaceId, ModuleKey, Enabled, EnabledByUserId, EnabledAt) VALUES ('default', 'cab', 0, NULL, NULL)", "UNIQUE", "014: one row per module per workspace"),
    ("INSERT INTO WorkspaceModules (WorkspaceId, ModuleKey, Enabled) VALUES ('default', 'ai', 1)", "CHECK", "014: an enabled module records who and when"),
    ("INSERT INTO WorkspaceModules (WorkspaceId, ModuleKey) VALUES ('nowhere', 'ai')", "FOREIGN KEY", "014: a module row needs a workspace"),
]:
    try:
        t13.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 015 (REOS-164): the three webhook tables are new and EMPTY (nothing is posted anywhere), nothing else changes, and their rules are live
t15 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "028":   # 028 adds a column to every root table: this check is about 015, so 028 is left out
        continue
    if s.name.startswith("015_"):
        before15 = shape(t15)
        rows15 = {t: t15.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "SyncAlerts")}
    t15.executescript(s.read_text())
check(all(t15.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("WebhookSubscriptions", "WebhookDeliveries", "WebhookDeliveryAttempts")), "015: no subscription, delivery or attempt is made by the script")
check({t: t15.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows15} == rows15, "015: existing rows are untouched")
check(t15.execute("SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND (name LIKE 'trg_Ws_WebhookSubscriptions_%' OR name LIKE 'trg_Ws_WebhookDeliver%' OR name = 'trg_Webhook_FinishedDeliveryIsFinal')").fetchone() == (6,), "015: the six webhook rules are in place")
for sql, want, label in [
    ("INSERT INTO WebhookSubscriptions (Id, Name, ProtectedUrl, UrlHmac, Host, EventTypes, CreatedByUserId, CreatedAt) VALUES ('s1', 'CI', 'CfDJ8x', printf('%064d', 1), 'hooks.example.com', 'release.created', 'u1', '2026-11-26T00:00:00Z')", None, "015: a subscription"),
    ("INSERT INTO WebhookSubscriptions (Id, Name, ProtectedUrl, UrlHmac, Host, EventTypes, CreatedByUserId, CreatedAt) VALUES ('s2', 'CI', 'CfDJ8x', printf('%064d', 1), 'hooks.example.com', '*', 'u1', '2026-11-26T00:00:00Z')", "UNIQUE", "015: the same address twice in a workspace is refused"),
    ("INSERT INTO WebhookDeliveries (Id, SubscriptionId, EventId, EventType, PayloadJson, NextAttemptAt, CreatedAt) VALUES ('d1', 's1', 'e1', 'release.created', '{}', '2026-11-26T00:00:00Z', '2026-11-26T00:00:00Z')", None, "015: a pending delivery"),
    ("UPDATE WebhookDeliveries SET Status = 'DeadLetter', NextAttemptAt = NULL, FinishedAt = '2026-11-26T01:00:00Z' WHERE Id = 'd1'", None, "015: a delivery is dead-lettered"),
    ("UPDATE WebhookDeliveries SET Status = 'Pending', NextAttemptAt = '2026-11-26T02:00:00Z', FinishedAt = NULL WHERE Id = 'd1'", "replay it", "015: a dead letter cannot go back to pending"),
    ("INSERT INTO SyncAlerts (Id, SourceSystem, Kind, Fingerprint, ErrorMessage, FirstOccurredAt, LastOccurredAt) VALUES ('sa9', 'Webhook', 'DeliveryFailed', 'fp9', 'x', '2026-11-26T00:00:00Z', '2026-11-26T00:00:00Z')", None, "015: a webhook delivery failure can be raised as an alert"),
]:
    try:
        t15.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after15 = shape(t15)
check({k: v for k, v in after15.items() if k in before15} == before15, "015: no existing table, index or trigger changes")

# Upgrade 016 (REOS-175/177): the five CAB tables are new and EMPTY, the 21 CAB triggers are live (workspace boundary, append-only, separation of duties)
t16 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "016": break   # later upgrades change what this one left alone (020 widens a CHECK and adds columns)
    t16.executescript(s.read_text())
check(all(t16.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("ChangeRequests", "CabMeetings", "CabAgendaItems", "CabAttendees", "CabDecisions")), "016: the CAB tables start empty")
check(t16.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Change_%' OR name LIKE 'trg_CabDecision_%' OR name LIKE 'trg_CabMeeting_%' OR name LIKE 'trg_Ws_Cab%' OR name LIKE 'trg_Ws_ChangeRequests_%')").fetchone() == (21,), "016: the 21 CAB triggers exist")
t16.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-11-26T00:00:00Z'), ('default', 'u2', 'Viewer', '2026-11-26T00:00:00Z');
INSERT INTO ChangeRequests (Id, ChangeKey, Title, ChangeType, Status, RequestedByUserId, CreatedByUserId, CreatedAt) VALUES ('c1', 'CHG-1', 'Patch', 'Normal', 'Submitted', 'u2', 'u2', '2026-11-26T00:00:00Z');
""")
for sql, want, label in [
    ("INSERT INTO CabDecisions (Id, ChangeRequestId, Decision, DecidedByUserId, DecidedAt) VALUES ('d1', 'c1', 'Approved', 'u2', '2026-11-26T01:00:00Z')", "you cannot approve or reject a change you requested", "016: the requester cannot approve their own change"),
    ("INSERT INTO CabDecisions (Id, ChangeRequestId, Decision, DecidedByUserId, DecidedAt) VALUES ('d1', 'c1', 'Approved', 'u1', '2026-11-26T01:00:00Z')", None, "016: a second person can"),
    ("UPDATE CabDecisions SET Decision = 'Rejected' WHERE Id = 'd1'", "immutable", "016: a decision cannot be edited"),
    ("DELETE FROM ChangeRequests WHERE Id = 'c1'", "kept for the record", "016: a change request cannot be deleted"),
]:
    try:
        t16.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)

# Upgrade 017 (REOS-184): AiActions and AiWorkspaceSettings are new and EMPTY, the 5 AI audit triggers are live, nothing else changes
t17 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "017": break   # later upgrades change what this one left alone (020 widens a CHECK and adds columns)
    if s.name.startswith("017_"):
        before17 = shape(t17)
        rows17 = {t: t17.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "SyncAlerts", "ChangeRequests")}
    t17.executescript(s.read_text())
check(all(t17.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("AiActions", "AiWorkspaceSettings")), "017: the AI tables start empty (no pause or opt-out is invented by the script)")
check({t: t17.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows17} == rows17, "017: existing rows are untouched")
check(t17.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_AiActions_%' OR name LIKE 'trg_AiAction_%')").fetchone() == (5,), "017: the five AI audit triggers exist")
t17.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-11-26T00:00:00Z');
INSERT INTO AiActions (Id, Feature, Provider, Model, PromptTemplateVersion, InputHash, Outcome, OutputText, OutputHash, RequestedByUserId, RequestedAt)
    VALUES ('a1', 'release-notes-draft', 'fake', 'small-model', 'release-notes/1', printf('%064d', 1), 'Completed', 'Draft', printf('%064d', 2), 'u1', '2026-11-26T00:00:00Z');
""")
for sql, want, label in [
    ("UPDATE AiActions SET OutputText = 'Rewritten' WHERE Id = 'a1'", "record does not change", "017: the model's output cannot be rewritten"),
    ("UPDATE AiActions SET Decision = 'Accepted', DecidedByUserId = 'u1', DecidedAt = '2026-11-26T01:00:00Z' WHERE Id = 'a1'", None, "017: the human decision is added"),
    ("UPDATE AiActions SET Decision = 'Rejected' WHERE Id = 'a1'", "decision on an AI action is final", "017: a decision is final"),
    ("DELETE FROM AiActions WHERE Id = 'a1'", "kept for the record", "017: an AI action cannot be deleted"),
    ("INSERT INTO AiWorkspaceSettings (WorkspaceId, Paused) VALUES ('default', 1)", None, "017: the workspace pause is stored"),
    ("INSERT INTO AiWorkspaceSettings (WorkspaceId, Paused) VALUES ('default', 0)", "UNIQUE", "017: one settings row per workspace"),
]:
    try:
        t17.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after17 = shape(t17)
check({k: v for k, v in after17.items() if k in before17} == before17, "017: no existing table, index or trigger changes")

# Upgrade 018 (REOS-185): AiAllowancePeriods, AiUsageLedger and AiCreditPacks are new and EMPTY, the 15 allowance triggers are live, nothing else changes
t18 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "018": break   # later upgrades change what this one left alone (020 widens a CHECK and adds columns)
    if s.name.startswith("018_"):
        before18 = shape(t18)
        rows18 = {t: t18.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "AiActions", "AiWorkspaceSettings")}
    t18.executescript(s.read_text())
check(all(t18.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("AiAllowancePeriods", "AiUsageLedger", "AiCreditPacks")), "018: the allowance tables start empty (no period, usage or pack is invented by the script)")
check({t: t18.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows18} == rows18, "018: existing rows are untouched")
check(t18.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_AiAllowancePeriods_%' OR name LIKE 'trg_AiPeriod_%' OR name LIKE 'trg_Ws_AiUsageLedger_%' OR name LIKE 'trg_AiLedger_%' OR name LIKE 'trg_Ws_AiCreditPacks_%' OR name LIKE 'trg_AiPack_%')").fetchone() == (15,), "018: the fifteen allowance triggers exist")
t18.executescript("""
INSERT INTO AiAllowancePeriods (Id, PeriodStart, PeriodEnd, IncludedMicroUsd, SoftCapPercent, ChatSharePercent, OpenedAt) VALUES ('p1', '2026-11-01', '2026-12-01', 3000000, 80, 50, '2026-11-26T00:00:00Z');
""")
for sql, want, label in [
    ("UPDATE AiAllowancePeriods SET ReservedMicroUsd = 3000001 WHERE Id = 'p1'", "allowance for this period is used up", "018: a reservation cannot take a month over its allowance"),
    ("UPDATE AiAllowancePeriods SET IncludedMicroUsd = 9 WHERE Id = 'p1'", "fixed when the period opens", "018: the allowance of an open month is fixed"),
    ("UPDATE AiAllowancePeriods SET ReservedMicroUsd = 100, ChatReservedMicroUsd = 100 WHERE Id = 'p1'", None, "018: chat reserves inside its share"),
    ("INSERT INTO AiAllowancePeriods (Id, PeriodStart, PeriodEnd, IncludedMicroUsd, SoftCapPercent, ChatSharePercent, OpenedAt) VALUES ('p9', '2026-11-01', '2026-12-01', 1, 80, 50, '2026-11-26T00:00:00Z')", "UNIQUE", "018: one period per workspace per month"),
    ("INSERT INTO AiCreditPacks (Id, PeriodId, MicroUsd, Source, GrantedAt) VALUES ('k1', 'p1', 5000000, 'Billing', '2026-11-26T00:00:00Z')", None, "018: a credit pack is granted"),
    ("UPDATE AiCreditPacks SET MicroUsd = 1 WHERE Id = 'k1'", "never changes once granted", "018: a credit pack is never edited"),
    ("DELETE FROM AiAllowancePeriods WHERE Id = 'p1'", "kept for the record", "018: an allowance period cannot be deleted"),
]:
    try:
        t18.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after18 = shape(t18)
check({k: v for k, v in after18.items() if k in before18} == before18, "018: no existing table, index or trigger changes")
# Upgrade 019 (REOS-167): EmailOutbox, EmailSuppressions and NotificationPreferences are new and EMPTY, the 7 email triggers are live, nothing else changes
t19 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "019": break   # later upgrades change what this one left alone (020 widens a CHECK and adds columns)
    if s.name.startswith("019_"):
        before19 = shape(t19)
        rows19 = {t: t19.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "SyncAlerts", "Notifications")}
    t19.executescript(s.read_text())
check(all(t19.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("EmailOutbox", "EmailSuppressions", "NotificationPreferences")), "019: the email tables start empty (nothing is queued, suppressed or preferred by the script)")
check({t: t19.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows19} == rows19, "019: existing rows are untouched")
check(t19.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_Email%' OR name LIKE 'trg_Email_%' OR name LIKE 'trg_Ws_NotificationPreferences_%')").fetchone() == (7,), "019: the seven email triggers exist")
t19.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-11-27T00:00:00Z');
INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt)
    VALUES ('e1', 'u1', 'u1@example.com', 'ApprovalRequested', 'Approval requested', 'Open it', '<p>Open it</p>', 'Pending', '2026-11-27T00:00:00Z', '2026-11-27T00:00:00Z');
""")
for sql, want, label in [
    ("UPDATE EmailOutbox SET Subject = 'Other' WHERE Id = 'e1'", "queued email does not change", "019: a queued message cannot be rewritten"),
    ("UPDATE EmailOutbox SET Status = 'Suppressed', NextAttemptAt = NULL, FinishedAt = '2026-11-27T00:01:00Z' WHERE Id = 'e1'", None, "019: a pending message can be suppressed"),
    ("UPDATE EmailOutbox SET Status = 'Pending', NextAttemptAt = '2026-11-27T00:02:00Z', FinishedAt = NULL WHERE Id = 'e1'", "does not change state again", "019: a finished message is final"),
    ("INSERT INTO EmailSuppressions (Id, Address, Reason, CreatedAt) VALUES ('s1', 'u1@example.com', 'Bounce', '2026-11-27T00:00:00Z')", None, "019: an address is suppressed"),
    ("INSERT INTO EmailSuppressions (Id, Address, Reason, CreatedAt) VALUES ('s2', 'U1@example.com', 'Bounce', '2026-11-27T00:00:00Z')", "UNIQUE", "019: once per address, whatever its capitals"),
    ("INSERT INTO NotificationPreferences (Id, UserId, Category, Channel, Mode, UpdatedAt) VALUES ('p1', 'u1', 'DecisionMade', 'Email', 'Daily', '2026-11-27T00:00:00Z')", None, "019: a preference is stored"),
]:
    try:
        t19.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after19 = shape(t19)
check({k: v for k, v in after19.items() if k in before19} == before19, "019: no existing table, index or trigger changes")

# Upgrade 020 (REOS-178): CabMeetingSeries is new and EMPTY; CabMeetings and CabAttendees gain columns and keep every row; EmailOutbox is rebuilt for 'CabInvitation' and keeps its rows and its four triggers; nothing else changes
t20 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "020":
        break
    t20.executescript(s.read_text())
t20.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-11-29T00:00:00Z');
INSERT INTO CabMeetings (Id, Title, StartsAt, EndsAt, ChairUserId, CreatedByUserId, CreatedAt) VALUES ('m1', 'Weekly CAB', '2026-12-01T15:00:00Z', '2026-12-01T16:00:00Z', 'u1', 'u1', '2026-11-29T00:00:00Z');
INSERT INTO CabAttendees (MeetingId, UserId) VALUES ('m1', 'u1');
INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt)
    VALUES ('e1', 'u1', 'u1@example.com', 'ApprovalRequested', 'Approval requested', 'Open it', '<p>Open it</p>', 'Pending', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z');
""")
before20 = shape(t20)
rows20 = {t: t20.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "CabMeetings", "CabAttendees", "EmailOutbox")}
for s in SCRIPTS:
    if s.name.startswith("020_"):
        t20.executescript(s.read_text())
check(t20.execute("SELECT COUNT(*) FROM CabMeetingSeries").fetchone() == (0,), "020: no series is invented by the script")
check({t: t20.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows20} == rows20, "020: existing rows are untouched (the rebuilt EmailOutbox kept its row)")
check(t20.execute("SELECT Response, RespondedAt, InvitedAt FROM CabAttendees WHERE MeetingId='m1'").fetchone() == ("NoResponse", None, None), "020: an existing attendee starts as NoResponse")
check(t20.execute("SELECT SeriesId, SeriesIndex FROM CabMeetings WHERE Id='m1'").fetchone() == (None, None), "020: an existing meeting has no series")
check(t20.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_CabMeetingSeries_%' OR name LIKE 'trg_Ws_CabMeetings_Series' OR name = 'trg_CabMeetings_SeriesFixed' OR name LIKE 'trg_CabAttendee_Response%')").fetchone() == (6,), "020: the six scheduling triggers exist")
check(t20.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='EmailOutbox'").fetchone() == (4,), "020: the rebuilt EmailOutbox has its four triggers again")
check(t20.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND tbl_name='EmailOutbox' AND name NOT LIKE 'sqlite_%'").fetchone() == (3,), "020: and its three indexes")
for sql, want, label in [
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e2', 'u1', 'u1@example.com', 'CabInvitation', 'Invitation', 'Open it', '<p>x</p>', 'Pending', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z')", None, "020: a CAB invitation can be queued"),
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e3', 'u1', 'u1@example.com', 'Marketing', 'Hi', 'x', '<p>x</p>', 'Pending', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z')", "CHECK", "020: another category is still refused"),
    ("UPDATE EmailOutbox SET Subject = 'Other' WHERE Id = 'e1'", "queued email does not change", "020: a queued message still cannot be rewritten"),
    ("UPDATE CabAttendees SET Response = 'Accepted' WHERE MeetingId = 'm1'", "carries the time", "020: a response needs its time"),
    ("UPDATE CabAttendees SET Response = 'Accepted', RespondedAt = '2026-11-29T01:00:00Z' WHERE MeetingId = 'm1'", None, "020: an attendee responds"),
    ("INSERT INTO CabMeetingSeries (Id, Pattern, OccurrenceCount, FirstStartsAt, DurationMinutes, ChairUserId, CreatedByUserId, CreatedAt) VALUES ('s1', 'Weekly', 7, '2026-12-01T15:00:00Z', 60, 'u1', 'u1', '2026-11-29T00:00:00Z')", "CHECK", "020: a count outside the fixed set is refused"),
    ("INSERT INTO CabMeetingSeries (Id, Pattern, OccurrenceCount, FirstStartsAt, DurationMinutes, ChairUserId, CreatedByUserId, CreatedAt) VALUES ('s1', 'Weekly', 8, '2026-12-01T15:00:00Z', 60, 'u1', 'u1', '2026-11-29T00:00:00Z')", None, "020: a weekly series of eight is stored"),
]:
    try:
        t20.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
untouched20 = {k: v for k, v in shape(t20).items() if k in before20 and k[1] not in ("CabMeetings", "CabAttendees", "EmailOutbox") and v[0] not in ("CabMeetings", "CabAttendees", "EmailOutbox")}
check(untouched20 == {k: v for k, v in before20.items() if k in untouched20}, "020: no other existing table, index or trigger changes")
# >>> UPGRADE 021 (REOS-166): InboundWebhookEndpoints and InboundWebhookDeliveries are new and EMPTY, the 5 inbound triggers are live, nothing else changes >>>
t21 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "021":
        break   # later upgrades rebuild tables this block looks at; each has its own block below
    if s.name.startswith("021_"):
        before21 = shape(t21)
        rows21 = {t: t21.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "SyncAlerts", "Notifications")}
    t21.executescript(s.read_text())
check(all(t21.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("InboundWebhookEndpoints", "InboundWebhookDeliveries")), "021: the inbound webhook tables start empty (no endpoint exists until an administrator makes one)")
check({t: t21.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows21} == rows21, "021: existing rows are untouched")
check(t21.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_InboundWebhook%' OR name LIKE 'trg_Inbound_%')").fetchone() == (5,), "021: the five inbound webhook triggers exist")
t21.executescript("""
INSERT INTO InboundWebhookEndpoints (Id, Name, Source, CreatedByUserId, CreatedAt) VALUES ('e1', 'GitHub', 'GitHub', 'u1', '2026-11-29T00:00:00Z');
INSERT INTO InboundWebhookDeliveries (Id, EndpointId, SenderDeliveryId, EventType, BodySha256, BodyBytes, Status, ErrorGuard, ErrorMessage, PayloadJson, ReceivedAt)
    VALUES ('d1', 'e1', 'g-1', 'deployment_status', '%s', 10, 'DeadLetter', 'UnknownService', 'No such service', '{}', '2026-11-29T00:00:00Z');
""" % ("a" * 64))
for sql, want, label in [
    ("UPDATE InboundWebhookDeliveries SET BodySha256 = '%s' WHERE Id = 'd1'" % ("b" * 64), "received webhook event does not change", "021: a received body hash cannot be rewritten"),
    ("UPDATE InboundWebhookDeliveries SET Status = 'Processed', PayloadJson = NULL, ErrorGuard = NULL, ErrorMessage = NULL, ProcessedAt = '2026-11-29T00:01:00Z' WHERE Id = 'd1'", None, "021: a dead letter can be processed"),
    ("UPDATE InboundWebhookDeliveries SET Status = 'DeadLetter', ErrorMessage = 'x', ProcessedAt = NULL WHERE Id = 'd1'", "does not change state again", "021: a processed delivery is final"),
    ("INSERT INTO InboundWebhookDeliveries (Id, EndpointId, SenderDeliveryId, EventType, BodySha256, BodyBytes, Status, ProcessedAt, ReceivedAt) VALUES ('d2', 'e1', 'g-1', 'ping', '%s', 1, 'Ignored', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z')" % ("c" * 64), "UNIQUE", "021: one record per sender delivery id"),
]:
    try:
        t21.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after21 = shape(t21)
check({k: v for k, v in after21.items() if k in before21} == before21, "021: no existing table, index or trigger changes")
# <<< UPGRADE 021 <<<

# >>> UPGRADE 022 (REOS-168): JiraWritebackSettings and JiraWritebacks are new and EMPTY (write-back is off), InboundWebhookEndpoints is rebuilt to accept Jira without losing a row, nothing else changes >>>
t22 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] > "022":
        break
    t22.executescript(s.read_text())
    if s.name.startswith("021_"):
        t22.executescript("""
        INSERT INTO InboundWebhookEndpoints (Id, Name, Source, CreatedByUserId, CreatedAt, SecretVersion) VALUES ('e1', 'GitHub', 'GitHub', 'u1', '2026-11-29T00:00:00Z', 3);
        INSERT INTO InboundWebhookDeliveries (Id, EndpointId, SenderDeliveryId, EventType, BodySha256, BodyBytes, Status, ProcessedAt, ReceivedAt) VALUES ('d1', 'e1', 'g-1', 'ping', '%s', 1, 'Ignored', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z');
        """ % ("a" * 64))
        before22 = shape(t22)
        rows22 = {t: t22.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "SyncAlerts", "InboundWebhookEndpoints", "InboundWebhookDeliveries")}
check(all(t22.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("JiraWritebackSettings", "JiraWritebacks")), "022: the Jira write-back tables start empty (no settings row = write-back is off)")
check({t: t22.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows22} == rows22, "022: existing rows are untouched, the rebuilt endpoint table keeps its row")
check(t22.execute("SELECT Id, Source, SecretVersion FROM InboundWebhookEndpoints").fetchall() == [("e1", "GitHub", 3)], "022: the rebuilt endpoint keeps its values")
check(t22.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_JiraWriteback%' OR name LIKE 'trg_Jira_%')").fetchone() == (8,), "022: the eight Jira write-back triggers exist")
t22.execute("PRAGMA foreign_keys=ON")
t22.execute("INSERT INTO InboundWebhookEndpoints (Id, Name, Source, CreatedByUserId, CreatedAt) VALUES ('e2', 'Jira', 'Jira', 'u1', '2026-12-02T00:00:00Z')")
check(t22.execute("SELECT Source FROM InboundWebhookEndpoints WHERE Id = 'e2'").fetchone() == ("Jira",), "022: an endpoint can now have the Jira source")
for sql, want, label in [
    ("INSERT INTO InboundWebhookEndpoints (Id, Name, Source, CreatedByUserId, CreatedAt) VALUES ('e3', 'X', 'Bitbucket', 'u1', '2026-12-02T00:00:00Z')", "CHECK", "022: another source is still refused"),
    ("UPDATE InboundWebhookEndpoints SET WorkspaceId = 'other' WHERE Id = 'e1'", "another workspace", "022: the rebuilt table keeps its workspace trigger"),
    ("INSERT INTO InboundWebhookDeliveries (Id, EndpointId, SenderDeliveryId, EventType, BodySha256, BodyBytes, Status, ProcessedAt, ReceivedAt) VALUES ('d9', 'nope', 'g-9', 'ping', '%s', 1, 'Ignored', '2026-11-29T00:00:00Z', '2026-11-29T00:00:00Z')" % ("c" * 64), "FOREIGN KEY", "022: a delivery still needs its endpoint"),
]:
    try:
        t22.execute(sql); check(False, label)
    except sqlite3.IntegrityError as e:
        check(want in str(e), label)
WB = "INSERT INTO JiraWritebacks (Id, ReleaseTrainId, IssueKey, Kind, DesiredValue, DesiredHash, Status, ApprovedAt, ApprovedByUserId, AppliedHash, AppliedAt, CreatedAt) VALUES (%s)"
H = "'%s'" % ("a" * 64)
for sql, want, label in [
    (WB % f"'w1', 'r1', 'PAY-1', 'Comment', 'hello', {H}, 'Pending', NULL, NULL, NULL, NULL, '2026-12-02T00:00:00Z'", None, "022: with no settings row a write-back can be queued (Pending)"),
    ("UPDATE JiraWritebacks SET Status = 'Approved', ApprovedAt = '2026-12-02T00:01:00Z', ApprovedByUserId = 'u1' WHERE Id = 'w1'", None, "022: a person approves it"),
    ("UPDATE JiraWritebacks SET Status = 'Applied', AppliedHash = '%s', AppliedAt = '2026-12-02T00:02:00Z' WHERE Id = 'w1'" % ("a" * 64), "switched off", "022: nothing is applied while write-back is off (no settings row)"),
    ("UPDATE JiraWritebacks SET IssueKey = 'PAY-2' WHERE Id = 'w1'", "keeps its release", "022: a write-back keeps its issue"),
    (WB % f"'w2', 'r1', 'PAY-1', 'Comment', 'again', {H}, 'Pending', NULL, NULL, NULL, NULL, '2026-12-02T00:00:00Z'", "UNIQUE", "022: one write-back per release, issue and kind"),
    ("INSERT INTO JiraWritebackSettings (WorkspaceId, WriteEnabled) VALUES ('default', 1)", "CHECK", "022: switching write-back on records who and when"),
    ("INSERT INTO JiraWritebackSettings (WorkspaceId, WriteEnabled, EnabledAt, EnabledByUserId) VALUES ('default', 1, '2026-12-02T00:03:00Z', 'u1')", None, "022: an administrator switches write-back on (approval stays required)"),
    (WB % f"'w3', 'r1', 'PAY-3', 'Status', 'Gated', {H}, 'Approved', '2026-12-02T00:00:00Z', NULL, NULL, NULL, '2026-12-02T00:00:00Z'", "requires a person to approve", "022: with approval required a write-back cannot start approved without a person"),
    ("UPDATE JiraWritebacks SET Status = 'Applied', AppliedHash = '%s', AppliedAt = '2026-12-02T00:04:00Z' WHERE Id = 'w1'" % ("a" * 64), None, "022: an approved write-back is applied once write-back is on"),
    ("UPDATE JiraWritebacks SET Status = 'Pending', ApprovedAt = NULL, ApprovedByUserId = NULL WHERE Id = 'w1'", None, "022: a later desired value starts Pending again"),
    ("UPDATE JiraWritebacks SET Status = 'Applied', AppliedHash = '%s', AppliedAt = '2026-12-02T00:05:00Z', ApprovedAt = '2026-12-02T00:05:00Z', ApprovedByUserId = 'u1' WHERE Id = 'w1'" % ("a" * 64), "only after it was approved", "022: a write-back is applied only from Approved"),
]:
    try:
        t22.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
after22 = shape(t22)
untouched22 = {k: v for k, v in after22.items() if k in before22 and k[1] != "InboundWebhookEndpoints" and v[0] != "InboundWebhookEndpoints"}
check(untouched22 == {k: v for k, v in before22.items() if k in untouched22}, "022: no other existing table, index or trigger changes")
# <<< UPGRADE 022 <<<

# >>> UPGRADE 023 (REOS-214): ExecDigestSettings, ExecDigestRecipients and ExecDigestSends are new and EMPTY (the digest is off), EmailOutbox is rebuilt to accept 'ExecDigest' without losing a row or its triggers and indexes, nothing else changes >>>
t23 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "023":
        break
    t23.executescript(s.read_text())
t23.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-12-03T00:00:00Z');
INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt)
    VALUES ('e1', 'u1', 'u1@example.com', 'ApprovalRequested', 'Approval requested', 'Open it', '<p>Open it</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z');
""")
before23 = shape(t23)
rows23 = {t: t23.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "EmailOutbox", "EmailSuppressions", "NotificationPreferences")}
for s in SCRIPTS:
    if s.name.startswith("023_"):
        t23.executescript(s.read_text())
check(all(t23.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("ExecDigestSettings", "ExecDigestRecipients", "ExecDigestSends")), "023: the digest tables start empty (no settings row = the digest is off)")
check({t: t23.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows23} == rows23, "023: existing rows are untouched (the rebuilt EmailOutbox kept its row)")
check(t23.execute("SELECT Id, Category, Status FROM EmailOutbox").fetchall() == [("e1", "ApprovalRequested", "Pending")], "023: the rebuilt outbox keeps its values")
check(t23.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_ExecDigest%' OR name LIKE 'trg_ExecDigest_%')").fetchone() == (12,), "023: the twelve executive digest triggers exist")
check(t23.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='EmailOutbox'").fetchone() == (4,), "023: the rebuilt EmailOutbox has its four triggers again")
check(t23.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND tbl_name='EmailOutbox' AND name NOT LIKE 'sqlite_%'").fetchone() == (3,), "023: and its three indexes")
t23.execute("PRAGMA foreign_keys=ON")
ED = "INSERT INTO ExecDigestSends (Id, PeriodKey, Kind, Status, Scope, SenderUserId, CreatedAt, NextAttemptAt) VALUES ('x1', 'schedule:2026-12-07T14:00:00Z', 'Schedule', 'Pending', 'Workspace', 'u1', '2026-12-07T14:00:00Z', '2026-12-07T14:10:00Z')"
for sql, want, label in [
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e2', 'u1', 'u1@example.com', 'ExecDigest', 'Weekly', 'x', '<p>x</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z')", None, "023: an executive digest copy can be queued"),
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e3', 'u1', 'u1@example.com', 'Marketing', 'Hi', 'x', '<p>x</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z')", "CHECK", "023: another category is still refused"),
    ("UPDATE EmailOutbox SET Subject = 'Other' WHERE Id = 'e1'", "queued email does not change", "023: a queued message still cannot be rewritten"),
    ("INSERT INTO ExecDigestSettings (WorkspaceId, ZoneId, Subject, SenderUserId) VALUES ('default', 'UTC', 'Weekly', 'u1')", None, "023: an administrator saves the settings (off)"),
    ("UPDATE ExecDigestSettings SET Enabled = 1, EnabledAt = '2026-12-03T00:01:00Z'", "at least one recipient", "023: it is not switched on with nobody to send to"),
    ("INSERT INTO ExecDigestRecipients (Id, UserId, CreatedByUserId, CreatedAt) VALUES ('r1', 'u1', 'u1', '2026-12-03T00:00:00Z')", None, "023: a recipient is added"),
    ("UPDATE ExecDigestSettings SET Enabled = 1, EnabledAt = '2026-12-03T00:01:00Z'", None, "023: it is switched on"),
    (ED, None, "023: a scheduled send is claimed"),
    (ED.replace("'x1'", "'x2'"), "UNIQUE", "023: the same scheduled period is claimed once only"),
    ("UPDATE ExecDigestSends SET PeriodKey = 'schedule:2026-12-14T14:00:00Z' WHERE Id = 'x1'", "keeps its period", "023: a send keeps its period"),
]:
    try:
        t23.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
untouched23 = {k: v for k, v in shape(t23).items() if k in before23 and k[1] != "EmailOutbox" and v[0] != "EmailOutbox"}
check(untouched23 == {k: v for k, v in before23.items() if k in untouched23}, "023: no other existing table, index or trigger changes")
# <<< UPGRADE 023 <<<
# >>> UPGRADE 024 (REOS-216): MilestoneDependencies is new and EMPTY (no milestone depends on another), its three triggers and index are live, no existing table, index or trigger changes >>>
t24 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "024":
        break
    t24.executescript(s.read_text())
t24.executescript("""
INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt) VALUES ('r3', 'R26.12', '2026-12-30', '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
INSERT INTO TrainMilestones (Id, ReleaseTrainId, Name, DueOn) VALUES ('m1', 'r1', 'Code complete', '2026-10-10'), ('m2', 'r1', 'UAT sign-off', '2026-10-20'), ('m3', 'r3', 'Cert ready', '2026-12-10');
""")
before24 = shape(t24)
rows24 = {t: t24.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "TrainMilestones", "AuditEvents", "EmailOutbox")}
for s in SCRIPTS:
    if s.name.startswith("024_"):
        t24.executescript(s.read_text())
check(t24.execute("SELECT COUNT(*) FROM MilestoneDependencies").fetchone() == (0,), "024: the dependency table starts empty (no milestone depends on another)")
check({t: t24.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows24} == rows24, "024: existing rows are untouched, milestones included")
check(t24.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_MilestoneDependencies%' OR name LIKE 'trg_MilestoneDep_%')").fetchone() == (3,), "024: the three dependency triggers exist")
check(t24.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND tbl_name='MilestoneDependencies' AND name NOT LIKE 'sqlite_%'").fetchone() == (1,), "024: and the one index")
t24.execute("PRAGMA foreign_keys=ON")
MD24 = "INSERT INTO MilestoneDependencies (Id, MilestoneId, DependsOnMilestoneId, CreatedByUserId, CreatedAt) VALUES (?, ?, ?, 'u1', '2026-12-03T00:00:00Z')"
for params, want, label in [
    (("d1", "m2", "m1"), None, "024: a milestone can depend on another of its release"),
    (("d2", "m3", "m2"), None, "024: and on a milestone of another release of the same workspace"),
    (("d3", "m1", "m3"), "cannot depend on itself", "024: a loop across releases is refused"),
    (("d4", "m1", "m1"), "cannot depend on itself", "024: a milestone cannot depend on itself"),
]:
    try:
        t24.execute(MD24, params); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
untouched24 = {k: v for k, v in shape(t24).items() if k in before24}
check(untouched24 == before24, "024: no other existing table, index or trigger changes")
# <<< UPGRADE 024 <<<

# >>> UPGRADE 025 (REOS-217): ScheduledReports, ScheduledReportRecipients and ScheduledReportSends are new and EMPTY (nothing is scheduled), EmailOutbox is rebuilt to accept 'ScheduledReport' without losing a row or its triggers and indexes, the executive digest's tables are untouched, nothing else changes >>>
t25 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "025":
        break
    t25.executescript(s.read_text())
t25.executescript("""
INSERT OR IGNORE INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('default', 'u1', 'GovernanceOfficer', '2026-12-03T00:00:00Z');
INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt)
    VALUES ('e1', 'u1', 'u1@example.com', 'ExecDigest', 'Weekly', 'x', '<p>x</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z');
INSERT INTO ExecDigestSettings (WorkspaceId, ZoneId, Subject, SenderUserId) VALUES ('default', 'UTC', 'Weekly', 'u1');
INSERT INTO ExecDigestRecipients (Id, UserId, CreatedByUserId, CreatedAt) VALUES ('dr1', 'u1', 'u1', '2026-12-03T00:00:00Z');
""")
before25 = shape(t25)
rows25 = {t: t25.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "EmailOutbox", "ExecDigestSettings", "ExecDigestRecipients", "ExecDigestSends")}
for s in SCRIPTS:
    if s.name.startswith("025_"):
        t25.executescript(s.read_text())
check(all(t25.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("ScheduledReports", "ScheduledReportRecipients", "ScheduledReportSends")), "025: the scheduled report tables start empty (no schedule = nothing is built or sent)")
check({t: t25.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows25} == rows25, "025: existing rows are untouched (the digest's settings and recipient, the rebuilt EmailOutbox's row)")
check(t25.execute("SELECT Id, Category, Status FROM EmailOutbox").fetchall() == [("e1", "ExecDigest", "Pending")], "025: the rebuilt outbox keeps its values")
check(t25.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_ScheduledReport%' OR name LIKE 'trg_ScheduledReport_%')").fetchone() == (17,), "025: the seventeen scheduled report triggers exist")
check(t25.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='EmailOutbox'").fetchone() == (4,), "025: the rebuilt EmailOutbox has its four triggers again")
check(t25.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND tbl_name='EmailOutbox' AND name NOT LIKE 'sqlite_%'").fetchone() == (3,), "025: and its three indexes")
check(t25.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('IX_ScheduledReports_Workspace','IX_ScheduledReportSends_Due','IX_ScheduledReportSends_Schedule')").fetchone() == (3,), "025: and the three new indexes")
t25.execute("PRAGMA foreign_keys=ON")
SC = "INSERT INTO ScheduledReports (Id, Name, ReportKey, Frequency, WeekDay, ZoneId, Subject, OwnerUserId, CreatedByUserId, CreatedAt) VALUES ('s1', 'Weekly gates', 'gates', 'Weekly', 1, 'UTC', 'Gate status', 'u1', 'u1', '2026-12-03T00:00:00Z')"
SD = "INSERT INTO ScheduledReportSends (Id, ScheduleId, PeriodKey, Kind, Status, OwnerUserId, ReportKey, Format, FiltersJson, CreatedAt, NextAttemptAt) VALUES ('x1', 's1', 'schedule:2026-12-07T14:00:00Z', 'Schedule', 'Pending', 'u1', 'gates', 'Html', '{}', '2026-12-07T14:00:00Z', '2026-12-07T14:10:00Z')"
for sql, want, label in [
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e2', 'u1', 'u1@example.com', 'ScheduledReport', 'Gates', 'x', '<p>x</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z')", None, "025: a scheduled report copy can be queued"),
    ("INSERT INTO EmailOutbox (Id, UserId, ToAddress, Category, Subject, BodyText, BodyHtml, Status, NextAttemptAt, CreatedAt) VALUES ('e3', 'u1', 'u1@example.com', 'Marketing', 'Hi', 'x', '<p>x</p>', 'Pending', '2026-12-03T00:00:00Z', '2026-12-03T00:00:00Z')", "CHECK", "025: another category is still refused"),
    ("UPDATE EmailOutbox SET Subject = 'Other' WHERE Id = 'e1'", "queued email does not change", "025: a queued message still cannot be rewritten"),
    (SC, None, "025: a schedule is made (a draft)"),
    ("UPDATE ScheduledReports SET Status = 'Active', ActivatedAt = '2026-12-03T00:01:00Z'", "at least one recipient", "025: it is not switched on with nobody to send to"),
    ("INSERT INTO ScheduledReportRecipients (Id, ScheduleId, UserId, CreatedByUserId, CreatedAt) VALUES ('r1', 's1', 'u1', 'u1', '2026-12-03T00:00:00Z')", None, "025: a recipient is added"),
    ("UPDATE ScheduledReports SET Status = 'Active', ActivatedAt = '2026-12-03T00:01:00Z'", None, "025: it is switched on"),
    (SD, None, "025: a scheduled send is claimed"),
    (SD.replace("'x1'", "'x2'"), "UNIQUE", "025: the same scheduled period is claimed once only"),
    ("UPDATE ScheduledReportSends SET PeriodKey = 'schedule:2026-12-14T14:00:00Z' WHERE Id = 'x1'", "keeps its schedule", "025: a send keeps its period"),
    ("UPDATE ExecDigestSettings SET Enabled = 1, EnabledAt = '2026-12-03T00:01:00Z'", None, "025: the executive digest still works on its own tables"),
]:
    try:
        t25.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
untouched25 = {k: v for k, v in shape(t25).items() if k in before25 and k[1] != "EmailOutbox" and v[0] != "EmailOutbox"}
check(untouched25 == {k: v for k, v in before25.items() if k in untouched25}, "025: no other existing table, index or trigger changes")
# <<< UPGRADE 025 <<<
# >>> UPGRADE 026 (REOS-169): ServiceNowWritebackSettings, ServiceNowChanges and ServiceNowCabObservations are new and EMPTY (write-back is off), nothing else changes >>>
t26 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "026":
        break
    t26.executescript(s.read_text())
before26 = shape(t26)
rows26 = {t: t26.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "StageGates", "AuditEvents", "SyncAlerts")}
for s in SCRIPTS:
    if s.name.startswith("026_"):
        t26.executescript(s.read_text())
check(all(t26.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("ServiceNowWritebackSettings", "ServiceNowChanges", "ServiceNowCabObservations")), "026: the ServiceNow write-back tables start empty (no settings row = write-back is off)")
check({t: t26.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows26} == rows26, "026: existing rows are untouched")
check(t26.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_ServiceNow%' OR name LIKE 'trg_SN_%')").fetchone() == (13,), "026: the thirteen ServiceNow write-back triggers exist")
check(t26.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('IX_ServiceNowChanges_Due','IX_ServiceNowCabObservations_Train')").fetchone() == (2,), "026: and its two indexes")
t26.execute("PRAGMA foreign_keys=ON")
SN = "INSERT INTO ServiceNowChanges (Id, ReleaseTrainId, ChangeType, ChangeModel, Operation, CorrelationId, DesiredValue, DesiredHash, Status, CreatedAt) VALUES ('c1', 'r1', 'normal', '%s', 'Create', 'releaseos:r1-0001', '{}', '%s', 'Pending', '2026-12-03T00:00:00Z')" % ("c" * 32, "a" * 64)
for sql, want, label in [
    (SN, None, "026: a Create can be queued Pending"),
    (SN.replace("'c1'", "'c2'"), "UNIQUE", "026: one change request per release"),
    ("UPDATE ServiceNowChanges SET ReleaseTrainId = 'r2' WHERE Id = 'c1'", "keeps its release", "026: a change request keeps its release"),
    ("UPDATE ServiceNowChanges SET Status = 'Approved', ApprovedAt = '2026-12-03T00:01:00Z', ApprovedByUserId = 'u1' WHERE Id = 'c1'", None, "026: a person approves it"),
    ("UPDATE ServiceNowChanges SET Status = 'Applied', AppliedHash = DesiredHash, AppliedAt = '2026-12-03T00:02:00Z', ChangeNumber = 'CHG0030001', SysId = '%s' WHERE Id = 'c1'" % ("d" * 32), "switched off", "026: nothing is applied while write-back is off (no settings row)"),
    ("INSERT INTO ServiceNowCabObservations (Id, ReleaseTrainId, ChangeNumber, Approval, RawApproval, EvidenceHash, ObservedAt) VALUES ('o1', 'r1', 'CHG0030001', 'Approved', 'approved', '%s', '2026-12-03T00:03:00Z')" % ("a" * 64), None, "026: a CAB observation is recorded"),
    ("UPDATE ServiceNowCabObservations SET Approval = 'Rejected' WHERE Id = 'o1'", "never changed", "026: an observation is never changed"),
    ("INSERT INTO ServiceNowCabObservations (Id, ReleaseTrainId, StageGateId, ChangeNumber, Approval, RawApproval, EvidenceHash, ObservedAt) VALUES ('o2', 'r2', 'g1', 'CHG0030001', 'Approved', 'approved', '%s', '2026-12-03T00:03:00Z')" % ("a" * 64), "another release", "026: an observation names a gate of its own release"),
]:
    try:
        t26.execute(sql); check(want is None, label)
    except sqlite3.IntegrityError as e:
        check(want is not None and want in str(e), label)
check(shape(t26).items() >= before26.items(), "026: no existing table, index or trigger changes")
# <<< UPGRADE 026 <<<
# >>> UPGRADE 027 (REOS-170): the six GitHub tables are new and EMPTY (nothing is read until an administrator registers an installation), 18 triggers and 4 indexes are added, and nothing existing changes >>>
t27 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "027":
        break
    t27.executescript(s.read_text())
before27 = shape(t27)
rows27 = {t: t27.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "InboundWebhookEndpoints", "SyncAlerts")}
for s in SCRIPTS:
    if s.name.startswith("027_"):
        t27.executescript(s.read_text())
GH27 = ("GitHubInstallations", "GitHubRepositories", "GitHubPullRequests", "GitHubTags", "GitHubManifests", "GitHubManifestItems")
check(all(t27.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in GH27), "027: the GitHub tables start empty (nothing is read until an installation is registered)")
check({t: t27.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows27} == rows27, "027: existing rows are untouched")
check(t27.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Ws_GitHub%' OR name LIKE 'trg_GitHub_%')").fetchone() == (18,), "027: the eighteen GitHub triggers exist")
check(t27.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name LIKE 'IX_GitHub%'").fetchone() == (4,), "027: and its four indexes")
after27 = shape(t27)
check({k: v for k, v in after27.items() if k in before27} == before27, "027: no existing table, index or trigger changes")
t27.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO GitHubInstallations (Id, InstallationId, AppId, AccountLogin, GrantedPermissions, CreatedByUserId, CreatedAt) VALUES ('g1', 1001, 55, 'acme', '{\"contents\":\"read\"}', 'u1', '2026-12-03T00:00:00Z')", None, "027: a read-only installation is accepted"),
    ("INSERT INTO GitHubInstallations (Id, InstallationId, AppId, AccountLogin, GrantedPermissions, CreatedByUserId, CreatedAt) VALUES ('g2', 1002, 55, 'acme', '{\"contents\":\"write\"}', 'u1', '2026-12-03T00:00:00Z')", "read-only", "027: an installation with write is refused"),
    ("UPDATE GitHubInstallations SET WorkspaceId = 'other' WHERE Id = 'g1'", "cannot move to another workspace", "027: an installation does not move workspace"),
]:
    try:
        t27.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 027 <<<
# >>> UPGRADE 028 (REOS-199): a populated database becomes ONE default tenant holding every workspace; no row changes meaning, every new rule is live >>>
t28 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "028":
        break
    t28.executescript(s.read_text())
t28.execute("INSERT INTO Workspaces (Id, Name, Slug, CreatedAt) VALUES ('w2', 'Payments EU', 'payments-eu', '2026-10-01T00:00:00Z')")
t28.execute("INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt) VALUES ('w2', 'u1', 'RTE', '2026-10-01T00:00:00Z')")
t28.execute("INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt, WorkspaceId) VALUES ('rw2', 'EU R1', '2026-11-30', '2026-10-01T00:00:00Z', '2026-10-01T00:00:00Z', 'w2')")
tables28 = [r[0] for r in t28.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name")]
cols28 = {t: [c[1] for c in t28.execute(f"PRAGMA table_info({t})")] for t in tables28}
before28 = {t: sorted(t28.execute(f"SELECT {', '.join(cols28[t])} FROM {t}").fetchall(), key=repr) for t in tables28}
populated28 = sum(1 for t in tables28 if before28[t])
for s in SCRIPTS:
    if s.name.startswith("028_"):
        t28.executescript(s.read_text())
after28 = {t: sorted(t28.execute(f"SELECT {', '.join(cols28[t])} FROM {t}").fetchall(), key=repr) for t in tables28}
check(after28 == before28 and populated28 >= 10, f"028: zero rows change meaning: every column of every row of {len(tables28)} tables is identical after the upgrade ({populated28} tables hold rows)")
withcol = [t for t in tables28 if "TenantId" in [c[1] for c in t28.execute(f"PRAGMA table_info({t})")]]
check(len(withcol) == 67 and "Workspaces" in withcol and "Users" in withcol and "ReleaseTrains" in withcol and "AuditEvents" in withcol, "028: TenantId is on Users, Workspaces and the 65 root tables, and nowhere else")
check(all(t28.execute(f"SELECT count(*) = COALESCE(sum(TenantId = 'default'), 0) FROM {t}").fetchone()[0] for t in withcol), "028: every existing row is in the default tenant")
check(t28.execute("SELECT Id, Name, Slug, Status FROM Tenants").fetchall() == [("default", "Default", "default", "Active")], "028: Tenants holds exactly the default tenant")
check(t28.execute("SELECT Id, TenantId FROM Workspaces ORDER BY Id").fetchall() == [("default", "default"), ("w2", "default")], "028: every existing workspace, the second one included, is inside the default tenant")
check(t28.execute("SELECT WorkspaceId, TenantId FROM ReleaseTrains WHERE Id = 'rw2'").fetchone() == ("w2", "default"), "028: a row of a non-default workspace keeps its workspace and takes the tenant")
check(t28.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger'").fetchone()[0] == 292 + 132 and t28.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'trg_Tn_%'").fetchone() == (132,), "028: 132 tenant triggers are added and the 292 before are all still there")
check(t28.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('IX_Workspaces_Tenant','IX_Users_Tenant')").fetchone() == (2,), "028: and two indexes")
check(t28.execute("PRAGMA foreign_key_check").fetchall() == [] and t28.execute("PRAGMA integrity_check").fetchone()[0] == "ok", "028: foreign_key_check and integrity_check clean")
t28.execute("PRAGMA foreign_keys=ON")
t28.execute("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('acme', 'Acme', 'acme', '2026-12-04T00:00:00Z')")
t28.execute("INSERT INTO Workspaces (Id, Name, Slug, CreatedAt, TenantId) VALUES ('wa', 'Acme prod', 'acme-prod', '2026-12-04T00:00:00Z', 'acme')")
for sql, want, label in [
    ("INSERT INTO Teams (Id, Handle, Name, WorkspaceId, TenantId) VALUES ('ta', 'ops', 'Ops', 'wa', 'acme')", None, "028: a row of Acme's workspace stamped Acme is accepted"),
    ("INSERT INTO Teams (Id, Handle, Name, WorkspaceId) VALUES ('tb', 'ops2', 'Ops', 'wa')", "must belong to the tenant of its workspace", "028: a row of Acme's workspace left in the default tenant is refused"),
    ("INSERT INTO Teams (Id, Handle, Name, WorkspaceId, TenantId) VALUES ('tc', 'ops3', 'Ops', 'default', 'acme')", "must belong to the tenant of its workspace", "028: a default-workspace row stamped Acme is refused"),
    ("UPDATE Teams SET TenantId = 'default' WHERE Id = 'ta'", "cannot move to another tenant", "028: a row never changes tenant"),
    ("UPDATE Workspaces SET TenantId = 'acme' WHERE Id = 'w2'", "cannot move to another tenant", "028: a workspace never changes tenant"),
    ("UPDATE Users SET TenantId = 'acme' WHERE Id = 'u1'", "cannot move to another tenant", "028: a person never changes tenant"),
    ("INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt, TenantId) VALUES ('wa', 'u1', 'RTE', '2026-12-04T00:00:00Z', 'acme')", "own tenant", "028: a person of the default tenant is not a member of Acme's workspace"),
    ("DELETE FROM Tenants WHERE Id = 'default'", "default tenant cannot be deleted", "028: the default tenant is kept"),
    ("DELETE FROM Tenants WHERE Id = 'acme'", "FOREIGN KEY", "028: a tenant that holds workspaces cannot be deleted"),
    ("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('t3', 'X', 'Bad Slug', '2026-12-04T00:00:00Z')", "CHECK", "028: a tenant slug is a URL segment"),
    ("INSERT INTO Teams (Id, Handle, Name, WorkspaceId, TenantId) VALUES ('td', 'ops4', 'Ops', 'wa', 'nobody')", "must belong to the tenant of its workspace", "028: an unknown tenant is refused before the foreign key"),
]:
    try:
        t28.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# the audit rows written by triggers carry the train's tenant
t28.execute("INSERT INTO Users (Id, Email, DisplayName, Role, TenantId) VALUES ('ua', 'a@acme.example', 'A', 'RTE', 'acme')")
t28.execute("INSERT INTO WorkspaceMembers (WorkspaceId, UserId, Role, AddedAt, TenantId) VALUES ('wa', 'ua', 'RTE', '2026-12-04T00:00:00Z', 'acme')")
t28.execute("INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt, WorkspaceId, TenantId) VALUES ('ra', 'Acme R1', '2026-12-30', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 'wa', 'acme')")
t28.execute("INSERT INTO StageGates (Id, ReleaseTrainId, GateName, SequenceOrder, OffsetDays, DueOn, OwnerUserId, Status, CertifiedByUserId, CertifiedAt, LastChangedByUserId, LastChangedAt) VALUES ('ga', 'ra', 'Readiness', 1, 3, '2026-12-27', 'ua', 'Certified', 'ua', '2026-12-04T00:00:00Z', 'ua', '2026-12-04T00:00:00Z')")
t28.execute("INSERT INTO ChecklistTasks (Id, StageGateId, TaskDescription, OwnerUserId, SequenceOrder, IsCompleted, LastChangedByUserId, LastChangedAt) VALUES ('ka', 'ga', 'x', 'ua', 1, 0, 'ua', '2026-12-04T00:00:01Z')")
check(t28.execute("SELECT Action, WorkspaceId, TenantId FROM AuditEvents WHERE EntityId = 'ga' AND Action = 'Decertified'").fetchall() == [("Decertified", "wa", "acme")], "028: the audit row a trigger writes for Acme's workspace carries Acme's tenant")
check(t28.execute("SELECT COUNT(*) FROM AuditEvents WHERE WorkspaceId = 'wa' AND TenantId <> 'acme'").fetchone() == (0,), "028: audit rows written by triggers for Acme's workspace are never stamped with another tenant")
# <<< UPGRADE 028 <<<
# >>> UPGRADE 029 (REOS-200): the eight SSO and SCIM tables are new and EMPTY (a tenant has no connection until its administrator sets one up), 17 triggers and 6 indexes are added, and nothing existing changes >>>
t29 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "029":
        break
    t29.executescript(s.read_text())
before29 = shape(t29)
rows29 = {t: t29.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces")}
for s in SCRIPTS:
    if s.name.startswith("029_"):
        t29.executescript(s.read_text())
SSO29 = ("TenantIdentityProviders", "TenantIdpCertificates", "TenantGroupRoleMappings", "ScimTokens", "ScimUsers", "ScimGroups", "ScimGroupMembers", "SsoAssertionReplays")
check(all(t29.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in SSO29), "029: the SSO and SCIM tables start empty (nobody's sign-in changes after the upgrade)")
check({t: t29.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows29} == rows29, "029: existing rows are untouched")
check(t29.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Sso_%' OR name LIKE 'trg_Scim_%')").fetchone() == (17,), "029: the seventeen SSO and SCIM triggers exist")
check(t29.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_TenantIdp_%' OR name LIKE 'UX_Scim%' OR name LIKE 'IX_Scim%' OR name LIKE 'IX_SsoAssertion%')").fetchone() == (6,), "029: and its six indexes")
after29 = shape(t29)
check({k: v for k, v in after29.items() if k in before29} == before29, "029: no existing table, index or trigger changes")
t29.execute("PRAGMA foreign_keys=ON")
t29.execute("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('acme', 'Acme', 'acme', '2026-12-04T00:00:00Z')")
t29.execute("INSERT INTO Users (Id, Email, DisplayName, Role, TenantId) VALUES ('ua', 'a@acme.example', 'A', 'RTE', 'acme')")
for sql, want, label in [
    ("INSERT INTO TenantIdentityProviders (Id, Protocol, DisplayName, Issuer, ClientId, CreatedByUserId, CreatedAt, TenantId) VALUES ('i1', 'Oidc', 'Acme', 'https://login.example/acme', 'c1', 'ua', '2026-12-04T00:00:00Z', 'acme')", None, "029: a connection for the tenant is accepted"),
    ("INSERT INTO TenantIdentityProviders (Id, Protocol, DisplayName, Issuer, ClientId, CreatedByUserId, CreatedAt, TenantId) VALUES ('i2', 'Oidc', 'Again', 'https://login.example/acme', 'c1', 'ua', '2026-12-04T00:00:00Z', 'default')", "UNIQUE", "029: one issuer belongs to one tenant"),
    ("UPDATE TenantIdentityProviders SET TenantId = 'default' WHERE Id = 'i1'", "cannot move to another tenant", "029: a connection never changes tenant"),
    ("UPDATE Users SET IdpIssuer = 'https://login.example/acme', IdpSubject = 's1' WHERE Id = 'u1'", "cannot be bound to an account of another tenant", "029: an identity of Acme is not bound to a default-tenant account"),
    ("INSERT INTO ScimTokens (Id, Name, TokenPrefix, TokenSha256, CreatedByUserId, CreatedAt, TenantId) VALUES ('s1', 'x', 'scim_ab', 'secret', 'ua', '2026-12-04T00:00:00Z', 'acme')", "CHECK", "029: a SCIM token is stored only as a SHA-256"),
]:
    try:
        t29.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 029 <<<
# >>> UPGRADE 030 (REOS-202): TenantKeys and SecretAccessLog are new and EMPTY (no key until a tenant's first secret), 12 triggers and 2 indexes are added, and nothing existing changes >>>
t30 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "030":
        break
    t30.executescript(s.read_text())
t30.execute("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('acme', 'Acme', 'acme', '2026-12-04T00:00:00Z')")
t30.execute("INSERT INTO Workspaces (Id, Name, Slug, CreatedAt, TenantId) VALUES ('wa', 'Acme prod', 'acme-prod', '2026-12-04T00:00:00Z', 'acme')")
t30.execute("INSERT INTO ReleaseTrains (Id, Title, TargetReleaseDate, CreatedAt, UpdatedAt, WorkspaceId, TenantId) VALUES ('ra', 'Acme R1', '2026-12-30', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z', 'wa', 'acme')")
tables30 = [r[0] for r in t30.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name")]
cols30 = {t: [c[1] for c in t30.execute(f"PRAGMA table_info({t})")] for t in tables30}
before30 = {t: sorted(t30.execute(f"SELECT {', '.join(cols30[t])} FROM {t}").fetchall(), key=repr) for t in tables30}
populated30 = sum(1 for t in tables30 if before30[t])
shape30 = shape(t30)
trig30 = t30.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger'").fetchone()[0]
for s in SCRIPTS:
    if s.name.startswith("030_"):
        t30.executescript(s.read_text())
after30 = {t: sorted(t30.execute(f"SELECT {', '.join(cols30[t])} FROM {t}").fetchall(), key=repr) for t in tables30}
check(after30 == before30 and populated30 >= 10, f"030: zero rows change: every column of every row of {len(tables30)} tables is identical after the upgrade ({populated30} tables hold rows)")
check(all(t30.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("TenantKeys", "SecretAccessLog")), "030: the two new tables start empty (no key exists until a tenant's first secret is written)")
check({k: v for k, v in shape(t30).items() if k in shape30} == shape30, "030: no existing table, index or trigger changes")
check(len(set(shape(t30)) - set(shape30)) == 2 + 12 + 2 and t30.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger'").fetchone()[0] == trig30 + 12,
      "030: exactly two tables, twelve triggers and two indexes are added")
check(t30.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Secrets_%' OR name IN ('trg_Tn_TenantKeys_TenantExists','trg_Tn_TenantKeys_Update','trg_Tn_SecretAccessLog_TenantExists','trg_Tn_SecretAccessLog_KeyTenant','trg_Tn_SecretAccessLog_Insert'))").fetchone() == (12,), "030: the twelve secret and tenant triggers exist")
check(t30.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('IX_TenantKeys_Active','IX_SecretAccessLog_Tenant')").fetchone() == (2,), "030: and its two indexes")
check(t30.execute("PRAGMA foreign_key_check").fetchall() == [] and t30.execute("PRAGMA integrity_check").fetchone()[0] == "ok", "030: foreign_key_check and integrity_check clean")
names30 = [r[0] for r in t30.execute("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY 1")]
check(len(names30) == 2 and all(n.endswith(("_Schema", "_Triggers")) for n in names30) and "20261204033411_Schema" not in names30, f"030: migration history moved to the current pair ({names30})")
t30.execute("PRAGMA foreign_keys=ON")
KEY30 = "INSERT INTO TenantKeys (Id, TenantId, KeyVersion, ProviderKind, KmsKeyRef, WrappedDataKey, CreatedAt) VALUES (?, ?, ?, 'Local', 'ref', 'd3JhcHBlZA==', '2026-12-04T00:00:00Z')"
LOG30 = "INSERT INTO SecretAccessLog (Id, TenantId, KeyId, SecretName, Operation, Outcome, WorkspaceId, OccurredAt) VALUES (?, ?, ?, 'connector:Jira', 'Read', 'Ok', ?, '2026-12-04T00:00:00Z')"
for sql, args, want, label in [
    (KEY30, ("k1", "acme", 1), None, "030: a first active key for Acme is accepted"),
    (KEY30, ("k2", "acme", 2), "UNIQUE", "030: a second active key for Acme is refused (one active key per tenant)"),
    (KEY30, ("k3", "default", 1), None, "030: the default tenant has its own active key"),
    (KEY30, ("k4", "nobody", 1), "must belong to an existing tenant", "030: a key of an unknown tenant is refused before the foreign key"),
    ("UPDATE TenantKeys SET TenantId = 'default' WHERE Id = 'k1'", (), "cannot move to another tenant", "030: a key never changes tenant"),
    ("UPDATE TenantKeys SET KeyVersion = 5 WHERE Id = 'k1'", (), "keeps its tenant, version, provider and creation time", "030: a key never changes version"),
    ("UPDATE TenantKeys SET WrappedDataKey = '' WHERE Id = 'k1'", (), "needs a wrapped data key", "030: an active key keeps its wrapped key"),
    ("DELETE FROM TenantKeys WHERE Id = 'k1'", (), "never deleted", "030: a key row is never deleted"),
    ("UPDATE TenantKeys SET Status = 'Destroyed', WrappedDataKey = '', DestroyedAt = '2026-12-04T01:00:00Z', DestroyReason = 'offboarded' WHERE Id = 'k3'", (), None, "030: a key is destroyed (crypto-shredding)"),
    ("UPDATE TenantKeys SET Status = 'Active' WHERE Id = 'k3'", (), "destroyed tenant key is final", "030: a destroyed key is final"),
    (LOG30, ("l1", "acme", "k1", "wa"), None, "030: a secret read of Acme's workspace is logged"),
    (LOG30, ("l2", "default", "k1", None), "cannot name the key of another tenant", "030: a log row cannot name another tenant's key"),
    (LOG30, ("l3", "default", None, "wa"), "must belong to the tenant of its workspace", "030: a log row of Acme's workspace stamped with the default tenant is refused"),
    ("UPDATE SecretAccessLog SET Outcome = 'Failed' WHERE Id = 'l1'", (), "append-only", "030: the access log is append-only (no edit)"),
    ("DELETE FROM SecretAccessLog WHERE Id = 'l1'", (), "append-only", "030: the access log is append-only (no delete)"),
]:
    try:
        t30.execute(sql, args)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
again30 = baseline_db()
for s in SCRIPTS:
    again30.executescript(s.read_text())
before30b = shape(again30)
try:
    again30.executescript([s for s in SCRIPTS if s.name.startswith("030_")][0].read_text())
    check(False, "030: running the script twice is refused")
except sqlite3.IntegrityError:
    again30.execute("ROLLBACK") if again30.in_transaction else None
    check(shape(again30) == before30b, "030: running the script twice is refused and changes nothing")
# <<< UPGRADE 030 <<<
# >>> UPGRADE 031 (REOS-201): the two job-queue tables are new and EMPTY (nothing is queued until a handler is switched to the queue), 5 triggers and 5 indexes are added, and nothing existing changes >>>
t31 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "031":
        break
    t31.executescript(s.read_text())
before31 = shape(t31)
rows31 = {t: t31.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "EmailOutbox", "ExportJobs")}
for s in SCRIPTS:
    if s.name.startswith("031_"):
        t31.executescript(s.read_text())
check(all(t31.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("Jobs", "JobSchedules")), "031: the job tables start empty (nothing is queued after the upgrade)")
check({t: t31.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows31} == rows31, "031: existing rows are untouched")
check(t31.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Job_%' OR name LIKE 'trg_JobSchedule_%')").fetchone() == (5,), "031: the five job triggers exist")
check(t31.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_Jobs_%' OR name LIKE 'IX_Jobs_%' OR name LIKE 'IX_JobSchedules_%')").fetchone() == (5,), "031: and its five indexes")
after31 = shape(t31)
check({k: v for k, v in after31.items() if k in before31} == before31, "031: no existing table, index or trigger changes")
t31.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO Jobs (Id, Type, IdempotencyKey, RunAt, CreatedAt) VALUES ('j1', 'email.pass', 'k1', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z')", None, "031: a job can be queued (tenant defaults to the default tenant)"),
    ("INSERT INTO Jobs (Id, Type, IdempotencyKey, RunAt, CreatedAt) VALUES ('j2', 'email.pass', 'k1', '2026-12-04T00:00:00Z', '2026-12-04T00:00:00Z')", "UNIQUE", "031: the same key twice is one job"),
    ("UPDATE Jobs SET TenantId = 'nobody' WHERE Id = 'j1'", "cannot move to another tenant", "031: a job never changes tenant"),
    ("UPDATE Jobs SET Status = 'Running' WHERE Id = 'j1'", "CHECK", "031: a running job needs its lease"),
]:
    try:
        t31.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 031 <<<
# >>> UPGRADE 032 (REOS-172): the two Microsoft 365 tables are new and EMPTY (write-back is off: nothing is sent to Microsoft 365 after the upgrade), 15 triggers and 2 indexes are added, and nothing existing changes >>>
t32 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "032":
        break
    t32.executescript(s.read_text())
before32 = shape(t32)
rows32 = {t: t32.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "SyncAlerts", "FreezeWindows", "Jobs")}
for s in SCRIPTS:
    if s.name.startswith("032_"):
        t32.executescript(s.read_text())
check(all(t32.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("Microsoft365Settings", "Microsoft365Items")), "032: the Microsoft 365 tables start empty (no settings row means write-back is off, nothing is sent)")
check({t: t32.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows32} == rows32, "032: existing rows are untouched")
check(t32.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_M365_%' OR name LIKE 'trg_%_Microsoft365%')").fetchone() == (15,), "032: the fifteen Microsoft 365 triggers exist")
check(t32.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name LIKE 'IX_Microsoft365%'").fetchone() == (2,), "032: and its two indexes")
after32 = shape(t32)
check({k: v for k, v in after32.items() if k in before32} == before32, "032: no existing table, index or trigger changes (nothing is rebuilt, SyncAlerts keeps its CHECK)")
t32.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO Microsoft365Settings (WorkspaceId) VALUES ('default')", None, "032: a settings row of the default workspace takes the default tenant and is OFF"),
    ("INSERT INTO Microsoft365Items (Id, Target, SubjectType, SubjectId, Operation, CorrelationKey, DesiredValue, DesiredHash, Status, CreatedAt) VALUES ('i1', 'OutlookEvent', 'FreezeWindow', 'f1', 'Create', 'f1-freeze@releasemgmt', '{}', printf('%064d', 0), 'Pending', '2026-12-04T00:00:00Z')", None, "032: an event can be queued Pending"),
    ("INSERT INTO Microsoft365Items (Id, Target, SubjectType, SubjectId, Operation, CorrelationKey, DesiredValue, DesiredHash, Status, CreatedAt) VALUES ('i2', 'OutlookEvent', 'FreezeWindow', 'f1', 'Create', 'f1-freeze@releasemgmt', '{}', printf('%064d', 0), 'Pending', '2026-12-04T00:00:00Z')", "UNIQUE", "032: the same subject twice is one item"),
    ("UPDATE Microsoft365Items SET TenantId = 'nobody' WHERE Id = 'i1'", "cannot move to another tenant", "032: an item never changes tenant"),
    ("UPDATE Microsoft365Items SET Status = 'Approved', ApprovedAt = '2026-12-04T00:00:00Z', ApprovedByUserId = 'u1' WHERE Id = 'i1'", None, "032: a person approves it"),
    ("UPDATE Microsoft365Items SET Status = 'Applied', AppliedHash = DesiredHash, AppliedAt = '2026-12-04T00:00:00Z', ExternalId = 'e1' WHERE Id = 'i1'", "switched off", "032: nothing is applied while write-back is off"),
]:
    try:
        t32.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
again32 = baseline_db()
for s in SCRIPTS:
    again32.executescript(s.read_text())
before32b = shape(again32)
try:
    again32.executescript([s for s in SCRIPTS if s.name.startswith("032_")][0].read_text())
    check(False, "032: running the script twice is refused")
except sqlite3.IntegrityError:
    again32.execute("ROLLBACK") if again32.in_transaction else None
    check(shape(again32) == before32b, "032: running the script twice is refused and changes nothing")
# <<< UPGRADE 032 <<<
# >>> UPGRADE 033 (REOS-173): the four Slack tables are new and EMPTY (a connection starts Disabled), 25 triggers and 5 indexes are added, and nothing existing changes >>>
t33 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "033":
        break
    t33.executescript(s.read_text())
before33 = shape(t33)
rows33 = {t: t33.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "Jobs", "SecretAccessLog")}
for s in SCRIPTS:
    if s.name.startswith("033_"):
        t33.executescript(s.read_text())
check(all(t33.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("SlackConnections", "SlackUserLinks", "SlackMessages", "SlackEvents")), "033: the Slack tables start empty (nothing is connected after the upgrade)")
check({t: t33.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows33} == rows33, "033: existing rows are untouched")
check(t33.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Slack_%' OR name LIKE 'trg_Ws_Slack%' OR name LIKE 'trg_Tn_Slack%')").fetchone() == (25,), "033: the 25 Slack triggers exist")
check(t33.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_Slack%' OR name LIKE 'IX_Slack%')").fetchone() == (5,), "033: and its five indexes")
check({k: v for k, v in shape(t33).items() if k in before33} == before33, "033: no existing table, index or trigger changes")
t33.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO SlackConnections (Id, SlackTeamId, SlackTeamName, CreatedByUserId, CreatedAt) VALUES ('c1', 'T01ACME', 'Acme', 'u1', '2026-12-04T00:00:00Z')", None, "033: a connection can be made, and starts Disabled in the default tenant"),
    ("INSERT INTO SlackMessages (Id, ConnectionId, Kind, ChannelId, ChannelName, Text, CreatedByUserId, CreatedAt) VALUES ('m1', 'c1', 'Announcement', 'C0ANN', 'announcements', 'hello', 'u1', '2026-12-04T00:00:00Z')", "sends nothing", "033: a Disabled connection sends nothing"),
    ("UPDATE SlackConnections SET SlackTeamId = 'T09OTHER' WHERE Id = 'c1'", "keeps its Slack workspace", "033: a connection keeps its Slack workspace"),
]:
    try:
        t33.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 033 <<<
# >>> UPGRADE 034 (REOS-171): the three protection tables are new and EMPTY (an App starts Disabled), 23 triggers and 5 indexes are added, and nothing existing changes >>>
t34 = baseline_db()
for s_ in SCRIPTS:
    if s_.name[:3] >= "034":
        break
    t34.executescript(s_.read_text())
before34 = shape(t34)
rows34 = {t: t34.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "Jobs", "SecretAccessLog", "GitHubInstallations")}
for s_ in SCRIPTS:
    if s_.name.startswith("034_"):
        t34.executescript(s_.read_text())
check(all(t34.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("GitHubProtectionApps", "GitHubProtectionRules", "GitHubProtectionDecisions")), "034: the protection tables start empty (nothing is decided for GitHub after the upgrade)")
check({t: t34.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows34} == rows34, "034: existing rows are untouched")
check(t34.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_GitHubProtection_%' OR name LIKE 'trg_Ws_GitHubProtection%' OR name LIKE 'trg_Tn_GitHubProtection%')").fetchone() == (23,), "034: the 23 protection triggers exist")
check(t34.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_GitHubProtection%' OR name LIKE 'IX_GitHubProtection%')").fetchone() == (5,), "034: and its five indexes")
check({k: v for k, v in shape(t34).items() if k in before34} == before34, "034: no existing table, index or trigger changes")
t34.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO GitHubProtectionApps (Id, AppId, CreatedByUserId, CreatedAt) VALUES ('a1', 777, 'u1', '2026-12-05T00:00:00Z')", None, "034: an App can be made, and starts Disabled in the default tenant"),
    ("INSERT INTO GitHubProtectionDecisions (Id, AppRowId, DeliveryId, DeploymentId, RunId, InstallationId, Repository, EnvironmentName, State, Reason, Comment, CallbackStatus, ReceivedAt, DecidedAt) VALUES ('d1', 'a1', 'del-1', 1, 2, 3, 'acme/shop', 'production', 'Rejected', 'no release', 'no release', 'Pending', '2026-12-05T00:00:00Z', '2026-12-05T00:00:00Z')", "decides nothing", "034: a Disabled App decides nothing"),
    ("UPDATE GitHubProtectionApps SET AppId = 999 WHERE Id = 'a1'", "keeps its GitHub App", "034: an App connection keeps its GitHub App"),
]:
    try:
        t34.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 034 <<<
# >>> UPGRADE 035 (REOS-203): the four billing tables are new and EMPTY (no subscription: today's behaviour), 21 triggers and 5 indexes are added, and nothing existing changes >>>
t35 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "035":
        break
    t35.executescript(s.read_text())
before35 = shape(t35)
rows35 = {t: t35.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "WorkspaceModules", "AiCreditPacks")}
for s in SCRIPTS:
    if s.name.startswith("035_"):
        t35.executescript(s.read_text())
check(all(t35.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("TenantSubscriptions", "TenantAddOns", "BillingInvoices", "BillingEvents")), "035: the billing tables start empty (no tenant has a subscription after the upgrade)")
check({t: t35.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows35} == rows35, "035: existing rows are untouched")
check(t35.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Bill_%' OR name LIKE 'trg_Tn_TenantSubscriptions%' OR name LIKE 'trg_Tn_TenantAddOns%' OR name LIKE 'trg_Tn_BillingInvoices%' OR name LIKE 'trg_Tn_BillingEvents%')").fetchone() == (21,), "035: the 21 billing triggers exist")
check(t35.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_TenantSubscriptions%' OR name LIKE 'UX_TenantAddOns%' OR name LIKE 'IX_TenantAddOns%' OR name LIKE 'IX_BillingInvoices%' OR name LIKE 'IX_BillingEvents%')").fetchone() == (5,), "035: and its five indexes")
check({k: v for k, v in shape(t35).items() if k in before35} == before35, "035: no existing table, index or trigger changes")
t35.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO TenantSubscriptions (Id, PlanKey, Status, TrialEndsAt, CreatedAt, TenantId) VALUES ('s1', 'team', 'Trialing', '2026-12-19T00:00:00Z', '2026-12-05T00:00:00Z', 'default')", None, "035: a trial subscription can be made for the default tenant"),
    ("INSERT INTO TenantSubscriptions (Id, PlanKey, Status, TrialEndsAt, CreatedAt, TenantId) VALUES ('s2', 'business', 'Trialing', '2026-12-19T00:00:00Z', '2026-12-05T00:00:00Z', 'default')", "UNIQUE", "035: a tenant has one live subscription"),
    ("UPDATE TenantSubscriptions SET TenantId = 'other' WHERE Id = 's1'", "tenant", "035: a subscription stays in its tenant"),
    ("DELETE FROM TenantSubscriptions WHERE Id = 's1'", "kept for the record", "035: a subscription is never deleted"),
]:
    try:
        t35.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 035 <<<

# >>> UPGRADE 036 (REOS-205): the five offboarding tables are new and EMPTY (no tenant is offboarding), 34 triggers and 5 indexes are added, and nothing existing changes >>>
t36 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "036":
        break
    t36.executescript(s.read_text())
before36 = shape(t36)
rows36 = {t: t36.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces", "TenantSubscriptions")}
for s in SCRIPTS:
    if s.name.startswith("036_"):
        t36.executescript(s.read_text())
check(all(t36.execute(f"SELECT COUNT(*) FROM {t}").fetchone() == (0,) for t in ("TenantOffboardings", "OffboardingChecklistItems", "TenantExports", "TenantLegalHolds", "TenantDeletionCertificates")), "036: the offboarding tables start empty (no tenant is offboarding after the upgrade)")
check({t: t36.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows36} == rows36, "036: existing rows are untouched")
check(t36.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Off_%' OR name LIKE 'trg_Tn_TenantOffboardings%' OR name LIKE 'trg_Tn_OffboardingChecklistItems%' OR name LIKE 'trg_Tn_TenantExports%' OR name LIKE 'trg_Tn_TenantLegalHolds%' OR name LIKE 'trg_Tn_TenantDeletionCertificates%')").fetchone() == (34,), "036: the 34 offboarding triggers exist")
check(t36.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND (name LIKE 'UX_TenantOffboardings%' OR name LIKE 'IX_TenantOffboardings%' OR name LIKE 'IX_TenantExports%' OR name LIKE 'IX_TenantLegalHolds%')").fetchone() == (5,), "036: and its five indexes")
check({k: v for k, v in shape(t36).items() if k in before36} == before36, "036: no existing table, index or trigger changes")
t36.execute("PRAGMA foreign_keys=ON")
t36.execute("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('acme', 'Acme', 'acme', '2026-12-05T00:00:00Z')")
OFF36 = "INSERT INTO TenantOffboardings (Id, Region, RetentionDays, BackupWindowDays, AuditRetentionYears, RequestedByUserId, RequestedAt, TenantId) VALUES ('{}', 'us', 30, 35, 7, 'u1', '2026-12-05T00:00:00Z', '{}')"
for sql, want, label in [
    (OFF36.format('o1', 'acme'), None, "036: an offboarding can be opened for a tenant"),
    (OFF36.format('o2', 'acme'), "UNIQUE", "036: one live offboarding per tenant"),
    (OFF36.format('o3', 'default'), "default tenant cannot be offboarded", "036: the default tenant is never offboarded"),
    ("UPDATE TenantOffboardings SET Status='Deleted', DeletedAt='2026-12-06T00:00:00Z', BackupsExpireAt='2027-01-10T00:00:00Z', AuditRetainUntil='2033-12-06T00:00:00Z' WHERE Id='o1'", "recorded request first", "036: a deletion needs a recorded request"),
    ("DELETE FROM TenantOffboardings WHERE Id='o1'", "kept for the record", "036: an offboarding is never deleted"),
]:
    try:
        t36.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 036 <<<
# >>> UPGRADE 037 (REOS-221): Tenants gains Region (every existing tenant takes 'us'), one trigger fixes it, and nothing else changes >>>
t37 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "037":
        break
    t37.executescript(s.read_text())
t37.execute("INSERT INTO Tenants (Id, Name, Slug, CreatedAt) VALUES ('acme', 'Acme', 'acme', '2026-12-05T00:00:00Z')")
before37 = shape(t37)
rows37 = {t: t37.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces")}
for s in SCRIPTS:
    if s.name.startswith("037_"):
        t37.executescript(s.read_text())
check({t: t37.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows37} == rows37, "037: existing rows are untouched")
check(t37.execute("SELECT group_concat(Id || '=' || Region) FROM (SELECT Id, Region FROM Tenants ORDER BY Id)").fetchone() == ("acme=us,default=us",), "037: every existing tenant, the default one included, is in region 'us'")
check(t37.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name = 'trg_Tenant_RegionFixed'").fetchone() == (1,), "037: the region-fixed trigger exists")
check({k: v for k, v in shape(t37).items() if k in before37 and k != ("table", "Tenants")} == {k: v for k, v in before37.items() if k != ("table", "Tenants")}, "037: no other table, index or trigger changes")
t37.execute("PRAGMA foreign_keys=ON")
for sql, want, label in [
    ("INSERT INTO Tenants (Id, Name, Slug, CreatedAt, Region) VALUES ('eu1', 'Eu One', 'eu-one', '2026-12-05T00:00:00Z', 'eu')", None, "037: a tenant can be created in the EU"),
    ("INSERT INTO Tenants (Id, Name, Slug, CreatedAt, Region) VALUES ('ap1', 'Ap One', 'ap-one', '2026-12-05T00:00:00Z', 'apac')", "CHECK", "037: only 'us' and 'eu' are regions"),
    ("UPDATE Tenants SET Region = 'us' WHERE Id = 'eu1'", "fixed at creation", "037: a tenant's region never changes"),
    ("UPDATE Tenants SET Region = 'eu' WHERE Id = 'eu1'", None, "037: writing the same region back is not a change"),
    ("UPDATE Tenants SET Name = 'Eu Renamed' WHERE Id = 'eu1'", None, "037: other columns of a tenant still change"),
]:
    try:
        t37.execute(sql)
        check(want is None, label)
    except sqlite3.DatabaseError as e:
        check(want is not None and want in str(e), label + f" ({e})")
# <<< UPGRADE 037 <<<
# >>> UPGRADE 038 (REOS-198): four shadowed rules are dropped, the rule that answered still answers, and nothing else changes >>>
DEAD38 = ("trg_Ws_AiCreditPacks_Update", "trg_Ws_GitHubManifests_Update", "trg_Ws_GitHubManifestItems_Update", "trg_Ws_ServiceNowCabObservations_Update")
t38 = baseline_db()
for s in SCRIPTS:
    if s.name[:3] >= "038":
        break
    t38.executescript(s.read_text())
before38 = shape(t38)
rows38 = {t: t38.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in ("Users", "ReleaseTrains", "AuditEvents", "Tenants", "Workspaces")}
check(all(("trigger", n) in before38 for n in DEAD38), "038: the four rules exist before the upgrade")
for s in SCRIPTS:
    if s.name.startswith("038_"):
        t38.executescript(s.read_text())
after38 = shape(t38)
check({t: t38.execute(f"SELECT COUNT(*) FROM {t}").fetchone()[0] for t in rows38} == rows38, "038: existing rows are untouched")
check(all(("trigger", n) not in after38 for n in DEAD38), "038: the four rules are gone")
check({k: v for k, v in before38.items() if k[1] not in DEAD38} == after38, "038: nothing else changes (no table, index or other trigger)")
check(all(("trigger", n) in after38 for n in ("trg_AiPack_Immutable", "trg_GitHub_ManifestIsSnapshot", "trg_GitHub_ManifestItemIsSnapshot", "trg_SN_CabObservationIsEvidence")), "038: the rules that shadowed them are still there")
# <<< UPGRADE 038 <<<
again = baseline_db()
for s in SCRIPTS:
    again.executescript(s.read_text())
before = shape(again)
try:
    again.executescript(SCRIPTS[0].read_text())
    check(False, "running an upgrade twice is refused")
except sqlite3.IntegrityError:
    again.execute("ROLLBACK") if again.in_transaction else None
    check(shape(again) == before, "running an upgrade twice is refused and changes nothing")

print(f"\n{len(failures)} failure(s)")
sys.exit(1 if failures else 0)
