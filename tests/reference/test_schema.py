"""Enforcement tests for db/schema.sql. Run from the repo root: python3 tests/reference/test_schema.py
Port every case to xUnit in M1 (same cases, same expected messages).
Opt-in second dialect (REOS-195): python3 tests/reference/test_schema.py --dialect postgres [--report]   (see tests/reference/dialect.py)"""
import sqlite3, json, sys, os

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import dialect
OPTS = dialect.parse_args(sys.argv[1:])
if __name__ == "__main__" and (OPTS.dialect != "sqlite" or OPTS.report):
    import pg_oracle                       # per-statement runner: a failing case or statement is recorded, the run goes on
    sys.exit(pg_oracle.run(os.path.abspath(__file__), OPTS))
DIALECT = dialect.backend(OPTS.dialect)

SCHEMA = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "db", "schema.sql")
NOW = '2026-10-20T14:00:00Z'
passed = failed = 0
RESULTS = []        # (section, label, ok, message, expect, should_pass), read by the --report runner
SECTION = ""

def db_fresh():
    db = DIALECT.connect(SCHEMA)
    db.executescript(f"""
    INSERT INTO Users(Id,Email,DisplayName,Role) VALUES
      ('rte','rte@x.com','Rae T.','RTE'),
      ('rm','rm@x.com','Rel Mgr','ReleaseManager'),
      ('gov1','g1@x.com','Gov One','GovernanceOfficer'),
      ('gov2','g2@x.com','Gov Two','GovernanceOfficer'),
      ('dev','dev@x.com','Dev','Viewer');
    INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt)
      VALUES('t1','R26.10','2026-10-30','High','{NOW}','{NOW}');
    INSERT INTO BundledProducts(Id,ReleaseTrainId,ProductName,VersionTag,ProjectCode)
      VALUES('p1','t1','Payments API','4.5.0','PAY'),('p2','t1','Card Portal','2.1.0','CRD');
    INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status,LastChangedByUserId) VALUES
      ('g1','t1','Code Freeze','Standard',1,5,'2026-10-23','Gated','rte','Pending','rte'),
      ('g2','t1','Compliance Sign-off','Compliance',2,2,'2026-10-28','Executing','gov1','InProgress','gov1');
    INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES
      ('k1','g1','Tag repos','rte',1),('k2','g2','SOX evidence uploaded','gov1',1);
    INSERT INTO RunbookSteps(Id,ReleaseTrainId,BundledProductId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES
      ('s1','t1','p1','R-001','PreCheck','Health check','rte','2026-10-30T02:00:00Z',10),
      ('s2','t1','p1','R-002','Deploy','Deploy Payments API','rte','2026-10-30T02:10:00Z',30);
    INSERT INTO StepDependencies(StepId,DependsOnStepId) VALUES('s2','s1');
    INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) SELECT 'default', Id, Role, '{NOW}' FROM Users;   -- the role triggers read the membership role (REOS-105)
    """)
    return db

def check(db, sql, should_pass, label, params=(), expect=None):
    """should_pass=False requires the error text to contain `expect` when given."""
    global passed, failed
    try:
        db.execute(sql, params)
        ok, msg = should_pass, "allowed"
    except DIALECT.blocked_errors as e:
        ok, msg = (not should_pass) and (expect is None or expect in str(e)), f"blocked: {e}"
    except DIALECT.other_errors as e:
        ok, msg = False, f"error: {e}"
    passed += ok; failed += (not ok)
    RESULTS.append((SECTION, label, bool(ok), msg, expect, should_pass))
    print(f"  {'PASS' if ok else 'FAIL'}  {label:<64} {msg}")

def assert_true(cond, label, detail=""):
    global passed, failed
    passed += bool(cond); failed += (not cond)
    RESULTS.append((SECTION, label, bool(cond), str(detail), None, None))
    print(f"  {'PASS' if cond else 'FAIL'}  {label:<64} {detail}")

def done_task(db, tid, who):
    db.execute("UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt=?,CompletedByUserId=?,LastChangedByUserId=? WHERE Id=?", (NOW, who, who, tid))

def start(db, gid, who):
    db.execute("UPDATE StageGates SET Status='InProgress',LastChangedByUserId=? WHERE Id=?", (who, gid))

def certify(gid, who, at=NOW):
    return f"UPDATE StageGates SET Status='Certified',CertifiedByUserId='{who}',CertifiedAt='{at}',LastChangedByUserId='{who}',LastChangedAt='{at}' WHERE Id='{gid}'"

GO_COND = "INSERT INTO GoNoGoConditions(Id,DecisionId,Text,OwnerUserId,ExpiresAt) VALUES(?,?,?,?,?)"
FREEZE = "INSERT INTO FreezeWindows(Id,Name,Kind,StartsAt,EndsAt,ProductPattern,CreatedByUserId) VALUES(?,?,?,?,?,?,?)"
OVERRIDE = "INSERT INTO FreezeOverrides(Id,FreezeWindowId,ReleaseTrainId,Reason,RequestedByUserId,ApprovedByUserId,ApprovedAt,ExpiresAt) VALUES(?,?,?,?,?,?,?,?)"
DECISION = "INSERT INTO GoNoGoDecisions(Id,ReleaseTrainId,Decision,DecidedByUserId,DecidedAt,GateSnapshotJson,NewTargetReleaseDate) VALUES(?,?,?,?,?,'{}',?)"
RUN = "INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES(?,?,?,?,?)"

print("Train lifecycle and gate lockout")
db = db_fresh()
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "skip Planning -> Executing", expect="Illegal train status transition")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'", False, "Gated while Code Freeze uncertified", expect="Gate lockout")
check(db, certify('g1','rte'), False, "certify gate with an open task", expect="open checklist tasks")
check(db, certify('g2','gov2'), False, "certify gate 2 before gate 1", expect="earlier gate")
done_task(db,'k1','rte')
check(db, certify('g1','rte'), False, "Pending -> Certified skips In progress", expect="Illegal gate status transition")
check(db, "UPDATE StageGates SET Status='InProgress' WHERE Id='g1'", True, "Pending -> In progress")
check(db, certify('g1','rte','2026-10-22T17:05:00Z'), True, "certify Code Freeze")
b = db.execute("SELECT PlannedReleaseDate, SnapshotJson FROM Baselines WHERE ReleaseTrainId='t1'").fetchone()
assert_true(b and len(json.loads(b[1])['products']) == 2 and len(json.loads(b[1])['steps']) == 2, "baseline auto-captured at Code Freeze", b[0] if b else None)
assert_true(db.execute("SELECT count(*) FROM AuditEvents WHERE Action IN ('AutoCaptured','EvidenceLocked')").fetchone()[0] == 2, "cascaded effects are audited (baseline, evidence lock)")
check(db, "INSERT INTO Baselines(Id,ReleaseTrainId,CapturedAt,PlannedReleaseDate,SnapshotJson) VALUES('b2','t1',?,'2026-10-30','{}')", False, "second baseline for a train", (NOW,), expect="UNIQUE")
check(db, "UPDATE Baselines SET PlannedReleaseDate='2026-11-30'", False, "edit baseline", expect="immutable")
check(db, "DELETE FROM Baselines", False, "delete baseline", expect="immutable")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'", True, "Planning -> Gated")
rows = db.execute("SELECT FromStatus,ToStatus,OccurredAt FROM GateTransitions WHERE StageGateId='g1' ORDER BY Id").fetchall()
assert_true(len(rows) == 2 and rows[1][2] == '2026-10-22T17:05:00Z', "transition log uses the service clock (LastChangedAt)", str(rows))
check(db, "DELETE FROM GateTransitions", False, "delete gate transition log", expect="append-only")
check(db, "UPDATE StageGates SET Status='Failed',CertifiedByUserId=NULL,CertifiedAt=NULL WHERE Id='g1'", False, "Certified -> Failed without reopening", expect="Illegal gate status transition")

print("Compliance gate: role, segregation of duties, waiver")
done_task(db,'k2','gov1')
check(db, certify('g2','rm'), False, "Release Manager certifies Compliance gate", expect="Governance Officers only")
check(db, certify('g2','gov1'), False, "certifier also completed a task in the gate (SoD)", expect="Segregation of duties")
check(db, "UPDATE StageGates SET Status='Waived',CertifiedByUserId='gov1',CertifiedAt=?,LastChangedByUserId='gov1' WHERE Id='g2'", False, "waive without approved waiver", (NOW,), expect="second approver")
db.execute("INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('w1','g2','Pen-test vendor slipped; CISO accepted risk','gov1',?)", (NOW,))
check(db, "UPDATE GateWaivers SET ApprovedByUserId='gov1',ApprovedAt=? WHERE Id='w1'", False, "waiver self-approval", (NOW,), expect="CHECK")
check(db, "UPDATE GateWaivers SET ApprovedByUserId='rm',ApprovedAt=? WHERE Id='w1'", False, "waiver approved by a Release Manager", (NOW,), expect="approved by a Governance Officer")
check(db, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('w2','g2','too short','gov1',?)", False, "waiver reason under 20 chars", (NOW,), expect="CHECK")
check(db, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,ApprovedByUserId,RequestedAt,ApprovedAt) VALUES('w3','g2','Inserted already approved by a viewer','gov1','dev',?,?)", False, "waiver inserted pre-approved by a Viewer", (NOW,NOW), expect="approved by a Governance Officer")
check(db, certify('g2','gov2'), True, "independent Governance Officer certifies")

print("Executing preconditions")
db.execute("UPDATE ReleaseTrains SET RiskTier='Moderate' WHERE Id='t1'")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "Executing with no Go decision", expect="recorded Go decision")
db.execute(DECISION, ('d1','t1','NoGo','rm','2026-10-29T15:00:00Z','2026-11-06'))
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "Executing when latest decision is NoGo", expect="recorded Go decision")
check(db, GO_COND, False, "condition on a NoGo decision", ('c0','d1','x','rm','2099-01-01T00:00:00Z'), expect="GoWithConditions")
db.execute(DECISION, ('d2','t1','GoWithConditions','rm','2026-10-29T16:00:00Z',None))
check(db, GO_COND, True, "expiring condition on a conditional Go", ('c1','d2','Load test by 22:00','rte','2000-01-01T00:00:00Z'))
check(db, "UPDATE GoNoGoDecisions SET Decision='Go'", False, "edit a recorded decision", expect="immutable")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "Executing with an expired, unclosed condition", expect="condition expired")
db.execute("UPDATE GoNoGoConditions SET ClosedAt=?, ClosedByUserId='rte' WHERE Id='c1'", (NOW,))
db.execute("UPDATE ReleaseTrains SET RiskTier='High' WHERE Id='t1'")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "High risk with no rehearsed rollback", expect="rehearsed rollback")
check(db, "UPDATE ReleaseTrains SET RollbackRehearsedAt=?, RollbackRehearsedByUserId='rte' WHERE Id='t1'", True, "record rollback rehearsal", (NOW,))
check(db, RUN, False, "Live run before Executing", ('r1','t1','Live',NOW,'rte'), expect="requires the train to be Executing")
check(db, RUN, True, "Rehearsal run any time", ('r0','t1','Rehearsal',NOW,'rte'))
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", True, "Gated -> Executing")

db2 = db_fresh()
db2.execute("UPDATE ReleaseTrains SET RiskTier='Low' WHERE Id='t1'")
db2.execute("UPDATE StageGates SET GateName='Build Verify' WHERE Id='g1'")   # not a freeze gate: no auto baseline
done_task(db2,'k1','rte'); start(db2,'g1','rte'); db2.execute(certify('g1','rte'))
db2.execute("UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'")
done_task(db2,'k2','gov1'); db2.execute(certify('g2','gov2'))
db2.execute(DECISION, ('d1','t1','Go','rm',NOW,None))
check(db2, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", False, "Executing with no baseline captured", expect="baseline")
check(db2, "UPDATE StageGates SET Status='InProgress',CertifiedByUserId=NULL,CertifiedAt=NULL WHERE Id='g2'", True, "reopen a certified gate (Certified -> In progress)")
check(db2, "UPDATE StageGates SET Status='Failed' WHERE Id='g2'", True, "In progress -> Failed")
check(db2, "UPDATE StageGates SET Status='InProgress', LastChangedByUserId=NULL WHERE Id='g2'", False, "gate status change with no actor", expect="LastChangedByUserId")

print("Condition expiry follows the service clock (LastChangedAt)")
db4 = db_fresh()
db4.execute("UPDATE ReleaseTrains SET RiskTier='Low' WHERE Id='t1'")
done_task(db4,'k1','rte'); start(db4,'g1','rte'); db4.execute(certify('g1','rte'))
db4.execute("UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'")
done_task(db4,'k2','gov1'); db4.execute(certify('g2','gov2'))
db4.execute(DECISION, ('d9','t1','GoWithConditions','rm','2026-10-29T15:00:00Z',None))
db4.execute(GO_COND, ('c9','d9','CISO sign-off','gov1','2026-10-30T05:30:00Z'))
check(db4, "UPDATE ReleaseTrains SET CurrentStatus='Executing', LastChangedAt='2026-10-30T06:00:00Z' WHERE Id='t1'", False, "service clock past condition expiry", expect="condition expired")
check(db4, "UPDATE ReleaseTrains SET CurrentStatus='Executing', LastChangedAt='2026-10-30T05:00:00Z' WHERE Id='t1'", True, "service clock before condition expiry")

print("Runbook execution")
check(db, RUN, True, "start Live run", ('r1','t1','Live',NOW,'rte'))
check(db, RUN, False, "second concurrent Live run", ('r2','t1','Live',NOW,'rte'), expect="UNIQUE")
db.execute("INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e1','r1','s1'),('e2','r1','s2')")
check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:12:00Z' WHERE Id='e2'", False, "start step before its dependency is done", expect="Dependency not complete")
check(db, "UPDATE StepExecutions SET Status='Skipped' WHERE Id='e1'", False, "skip without a comment", expect="CHECK")
check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:01:00Z' WHERE Id='e1'", True, "start step 1")
check(db, "UPDATE StepExecutions SET Status='Done',ActualEndAt='2026-10-30T02:14:00Z' WHERE Id='e1'", True, "finish step 1")
db.execute(FREEZE, ('f1','Q4 close freeze','Freeze','2026-10-30T00:00:00Z','2026-10-31T00:00:00Z','Payments*','gov1'))
check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:15:00Z' WHERE Id='e2'", False, "Deploy step inside matching freeze, no override", expect="Freeze window")
R = 'Regulatory fix must ship before month-end close'
check(db, OVERRIDE, False, "freeze override self-approved", ('o0','f1','t1',R,'rm','rm',NOW,'2026-10-30T06:00:00Z'), expect="CHECK")
check(db, OVERRIDE, False, "freeze override approved by an RTE", ('o0','f1','t1',R,'rm','rte',NOW,'2026-10-30T06:00:00Z'), expect="Release Manager or Governance Officer")
db.execute(OVERRIDE, ('o1','f1','t1',R,'rm','gov1',NOW,'2026-10-30T02:10:00Z'))
check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:15:00Z' WHERE Id='e2'", False, "override expired before step start", expect="Freeze window")
check(db, "UPDATE FreezeOverrides SET ExpiresAt='2099-01-01T00:00:00Z' WHERE Id='o1'", False, "extend an override in place", expect="immutable")
check(db, "DELETE FROM FreezeOverrides WHERE Id='o1'", False, "delete an override", expect="immutable")
check(db, OVERRIDE, True, "renew override with a new row", ('o2','f1','t1',R,'rm','gov1',NOW,'2026-10-30T06:00:00Z'))
check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:15:00Z' WHERE Id='e2'", True, "Deploy step with valid override")

print("Completion and PIR")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Complete' WHERE Id='t1'", False, "Complete without close code", expect="CHECK")
check(db, "UPDATE ReleaseTrains SET CurrentStatus='Complete', CloseCode='SuccessfulWithIssues', LastChangedByUserId='rte', LastChangedAt='2026-10-30T09:30:00Z' WHERE Id='t1'", True, "Complete, successful with issues")
pir = db.execute("SELECT RequiredReason, Status FROM PostImplementationReviews WHERE ReleaseTrainId='t1'").fetchone()
assert_true(pir == ('CloseCode=SuccessfulWithIssues','Required'), "PIR auto-required", str(pir))
a = db.execute("SELECT a.ActorUserId, a.OccurredAt, a.EntityId = p.Id FROM AuditEvents a JOIN PostImplementationReviews p ON p.ReleaseTrainId='t1' WHERE a.Action='AutoRequired'").fetchone()
assert_true(a == ('rte','2026-10-30T09:30:00Z',1), "PIR creation audited: actor, service time, PIR id", str(a))

print("Decertify on change, evidence locking")
db = db_fresh()
db.execute("INSERT INTO Attachments(Id,ReleaseTrainId,EntityType,EntityId,FileName,ContentType,SizeBytes,Sha256,StoragePath,UploadedByUserId,UploadedAt) VALUES('a1','t1','Task','k1','tags.txt','text/plain',120,?,'/ev/a1','rte',?)", ('a'*64, NOW))
done_task(db,'k1','rte'); start(db,'g1','rte'); db.execute(certify('g1','rte'))
assert_true(db.execute("SELECT IsLocked FROM Attachments WHERE Id='a1'").fetchone()[0] == 1, "evidence locked when gate certifies")
check(db, "UPDATE Attachments SET IsLocked=0 WHERE Id='a1'", False, "unlock locked evidence", expect="locked evidence")
check(db, "DELETE FROM Attachments WHERE Id='a1'", False, "delete locked evidence", expect="locked evidence")
check(db, "UPDATE Attachments SET FileName='x' WHERE Id='a1'", False, "rename locked evidence", expect="locked evidence")
db.execute("UPDATE ChecklistTasks SET IsCompleted=0,CompletedAt=NULL,CompletedByUserId=NULL,LastChangedByUserId='dev',LastChangedAt='2026-10-21T09:00:00Z' WHERE Id='k1'")
g = db.execute("SELECT Status, LastChangedByUserId FROM StageGates WHERE Id='g1'").fetchone()
assert_true(g == ('InProgress','dev'), "reopening a task decertifies its gate, actor = reopener", str(g))
assert_true(db.execute("SELECT count(*) FROM AuditEvents WHERE Action='Decertified' AND ActorUserId='dev'").fetchone()[0] == 1, "decertify is audited with the reopener")
done_task(db,'k1','rte'); db.execute(certify('g1','rte'))
db.execute("INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder,LastChangedByUserId) VALUES('k9','g1','Late add','rte',2,'rm')")
g = db.execute("SELECT Status, LastChangedByUserId FROM StageGates WHERE Id='g1'").fetchone()
assert_true(g == ('InProgress','rm'), "adding a task to a certified gate decertifies it, actor = adder", str(g))

print("Open item 14: empty Compliance gate")
db3 = db_fresh()
done_task(db3,'k1','rte'); start(db3,'g1','rte'); db3.execute(certify('g1','rte'))
db3.execute("DELETE FROM ChecklistTasks WHERE Id='k2'")
check(db3, certify('g2','gov2'), False, "certify Compliance gate with zero tasks", expect="at least one task")
db3.execute("UPDATE StageGates SET GateClass='Standard' WHERE Id='g2'")
check(db3, certify('g2','gov2'), True, "Standard gate with zero tasks may certify")

print("Audit, dispatches, imports, integrations, session")
db.execute("INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action) VALUES(?,'Train','t1','Create')", (NOW,))
check(db, "UPDATE AuditEvents SET Action='x'", False, "edit audit row", expect="append-only")
check(db, "DELETE FROM AuditEvents", False, "delete audit row", expect="append-only")
db.execute("INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct1','t1','T-1','All','s','b')")
db.execute("INSERT INTO CommDispatches(Id,CommTemplateId,Channel,HydratedSubject,HydratedBody,DispatchedByUserId,DispatchedAt,Outcome) VALUES('cd1','ct1','Copy','s','b','rte',?,'Handed')", (NOW,))
check(db, "UPDATE CommDispatches SET HydratedBody='edited'", False, "edit a sent message", expect="immutable")
check(db, "DELETE FROM CommDispatches", False, "delete a sent message", expect="immutable")
db.execute("INSERT INTO ImportJobs(Id,Kind,FileName,Sha256,RowCount,ErrorCount,ErrorsJson,Status,UploadedByUserId,CreatedAt) VALUES('i1','Tasks','t.csv','x',40,2,'[{\"row\":7,\"column\":\"Owner\",\"message\":\"unknown @ops-db\"}]','Previewed','rte',?)", (NOW,))
check(db, "UPDATE ImportJobs SET Status='Committed' WHERE Id='i1'", False, "commit import with row errors", expect="row errors")
check(db, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h1','x','hooks.example.com','https://hooks.example.com/T/B/secret',?,'Generic')", False, "webhook URL stored in clear", ('a'*64,), expect="CHECK")
db.execute("INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h2','x','hooks.example.com','CfDJ8AAAA',?,'Generic')", ('b'*64,))
check(db, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h3','y','hooks.example.com','CfDJ8BBBB',?,'Generic')", False, "same webhook address twice (keyed hash)", ('b'*64,), expect="UNIQUE")
check(db, "INSERT INTO UserSessionState(UserId,ClientId,SchemaVersion,UIStateJson,LastActivityAt) VALUES('rte','c1',1,'{bad',?)", False, "invalid UI state JSON", (NOW,), expect="CHECK")
check(db, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('x1','Jira','AuthFailed','fp1','401',?,?)", True, "open sync alert", (NOW,NOW))
check(db, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('x2','Jira','AuthFailed','fp1','401',?,?)", False, "duplicate open alert (must increment count)", (NOW,NOW), expect="UNIQUE")
check(db, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('x3','SyncEngine','Stalled','fp2','no cycle in 15 min',?,?)", True, "watchdog stall is storable", (NOW,NOW))
check(db, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('x4','Backup','BackupFailed','fp3','disk full',?,?)", True, "backup failure is storable", (NOW,NOW))
db.execute("INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('it1','rte',?,?)", ('b'*64, NOW))
check(db, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('it2','rte',?,?)", False, "second active ICS token for a user", ('c'*64, NOW), expect="UNIQUE")
check(db, "INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw1','t1','2026-10-30T06:00:00Z','2026-10-30T10:00:00Z')", True, "deployment window")
check(db, "INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw2','t1','2026-10-31T06:00:00Z','2026-10-31T10:00:00Z')", False, "second window for a train (one per train in v1)", expect="UNIQUE")

print("Identity binding and sign-out (Q-SEC-B8, Q-SEC-B5)")
check(db, "UPDATE Users SET IdpIssuer='https://idp.example/',IdpSubject='sub-rte' WHERE Id='rte'", True, "bind a user to an IdP issuer + subject")
check(db, "UPDATE Users SET IdpIssuer='https://idp.example/',IdpSubject='sub-rte' WHERE Id='rm'", False, "same issuer + subject bound to a second user", expect="UNIQUE")
check(db, "UPDATE Users SET IdpIssuer='https://other.example/',IdpSubject='sub-rte' WHERE Id='rm'", True, "same subject at another issuer is another identity")
check(db, "UPDATE Users SET IdpIssuer='https://idp.example/' WHERE Id='dev'", False, "issuer without subject", expect="CHECK")
check(db, "INSERT INTO SessionRevocations(SessionId,UserId,RevokedAt,ExpiresAt) VALUES('ab12','rte',?,'2026-10-21T02:00:00Z')", True, "record a signed-out session", (NOW,))
check(db, "INSERT INTO SessionRevocations(SessionId,UserId,RevokedAt,ExpiresAt) VALUES('ab12','rte',?,'2026-10-21T02:00:00Z')", False, "same session revoked twice", (NOW,), expect="UNIQUE")

print("Train milestones (informational key dates)")
db5 = db_fresh()
db5.execute("INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops')")
M = "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,OwnerTeamId,IsDone,DoneAt,DoneByUserId) VALUES(?,'t1',?,?,?,?,?,?,?)"
check(db5, M, True, "milestone with no owner", ('m1','Code complete','2026-10-16',None,None,0,None,None))
check(db5, M, False, "milestone owned by a user and a team", ('m2','UAT sign-off','2026-10-21','rte','tm1',0,None,None), expect="CHECK")
check(db5, M, False, "milestone name over 200 characters", ('m3','x'*201,'2026-10-21',None,None,0,None,None), expect="CHECK")
check(db5, M, False, "milestone due date that is not a date", ('m4','UAT sign-off','2026-10-32',None,None,0,None,None), expect="CHECK")
check(db5, M, False, "done milestone without who and when", ('m5','UAT sign-off','2026-10-21',None,'tm1',1,None,None), expect="CHECK")

print("Workspaces: membership, per-workspace uniqueness, and the boundary (D45, REOS-104)")
db6 = db_fresh()
H = lambda c: c * 64
db6.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu','{NOW}');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','ops','Ops EU','w2');
INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind,WorkspaceId) VALUES('h2','EU','hooks.example.com','CfDJ8EU','{H('e')}','Generic','w2');
INSERT INTO TrainTemplates(Id,Name) VALUES('tp1','Monthly');
INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('tp2','Monthly','w2');
INSERT INTO CommTemplateLibrary(Id,TemplateType,Name,Audience,SubjectLine,MarkdownBody,WorkspaceId) VALUES('lib2','Tminus28','T-28','All','s','b','w2');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{NOW}','{NOW}','w2');
INSERT INTO BundledProducts(Id,ReleaseTrainId,ProductName,VersionTag,ProjectCode) VALUES('p9','t2','EU API','1.0.0','EU');
INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,LastChangedByUserId) VALUES('gw','t2','Readiness',1,3,'2026-11-25','rte','rte');
INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s9','t2','R-001','EU deploy','rte','2026-11-30T02:00:00Z',10);
INSERT INTO FreezeWindows(Id,Name,StartsAt,EndsAt,CreatedByUserId,WorkspaceId) VALUES('f2','EU freeze','2026-10-01T00:00:00Z','2026-12-31T00:00:00Z','rm','w2');
""")
assert_true(db6.execute("SELECT Name, Slug FROM Workspaces WHERE Id='default'").fetchone() == ('Default', 'default'), "the default workspace exists in a new database")
assert_true(db6.execute("SELECT WorkspaceId FROM ReleaseTrains WHERE Id='t1'").fetchone() == ('default',), "a root row written without a workspace lands in the default one")
roots = [t for (t,) in db6.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT IN ('Workspaces','WorkspaceMembers','WorkspaceModules','AiWorkspaceSettings')")
         if 'WorkspaceId' in [c[1] for c in db6.execute(f"PRAGMA table_info({t})")]]
assert_true(sorted(roots) == sorted(['Teams','Holidays','TrainTemplates','CommTemplateLibrary','ReleaseTrains','FreezeWindows','SyncAlerts','WebhookDestinations',
            'Notifications','ImportJobs','ExportJobs','IcsTokens','ConnectorState','AuditEvents',
            'ReleaseTypes','ReleaseVersions','Environments','CatalogServices','Clients','ReleaseClientDates','IngestKeys','Deployments','MetricSamples','MetricRollups','ThresholdBreaches','DeploymentControlActions',
            'ApprovalPolicies','Approvals','ApiTokens','IdempotencyKeys','WebhookSubscriptions','WebhookDeliveries','WebhookDeliveryAttempts','ChangeRequests','CabMeetings','CabMeetingSeries',
            'AiActions','AiAllowancePeriods','AiUsageLedger','AiCreditPacks','EmailOutbox','EmailSuppressions','NotificationPreferences','InboundWebhookEndpoints','InboundWebhookDeliveries','JiraWritebackSettings','JiraWritebacks','ExecDigestSettings','ExecDigestRecipients','ExecDigestSends','ScheduledReports','ScheduledReportRecipients','ScheduledReportSends','ServiceNowWritebackSettings','ServiceNowChanges','ServiceNowCabObservations',
            'GitHubInstallations','GitHubRepositories','GitHubPullRequests','GitHubTags','GitHubManifests','GitHubManifestItems',
            'Microsoft365Settings','Microsoft365Items',   # UPGRADE 032 (REOS-172)
            'SlackConnections','SlackUserLinks','SlackMessages','SlackEvents',   # UPGRADE 033 (REOS-173)
            'GitHubProtectionApps','GitHubProtectionRules','GitHubProtectionDecisions',   # UPGRADE 034 (REOS-171)
            'SecretAccessLog']), "WorkspaceId on every root table, and only there", str(sorted(roots)))
# UPGRADE 038: four tables are covered by a BEFORE UPDATE rule with no column list (nothing in them ever changes), which fires first, so they carry no separate move rule
IMMUTABLE_COVER = {'AiCreditPacks': 'trg_AiPack_Immutable', 'GitHubManifests': 'trg_GitHub_ManifestIsSnapshot', 'GitHubManifestItems': 'trg_GitHub_ManifestItemIsSnapshot', 'ServiceNowCabObservations': 'trg_SN_CabObservationIsEvidence'}
moving = [t for t in roots if t not in ('AuditEvents', 'SecretAccessLog')
          and not db6.execute(f"SELECT 1 FROM sqlite_master WHERE type='trigger' AND name=?", (IMMUTABLE_COVER.get(t, f'trg_Ws_{t}_Update'),)).fetchone()]
assert_true(moving == [], "every root table but the append-only audit log and secret access log refuses a change of workspace", str(moving))
check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','X','Payments-EU',?)", False, "workspace slug with capitals", (NOW,), expect="CHECK")
check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','X','payments eu',?)", False, "workspace slug with a space", (NOW,), expect="CHECK")
check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','  ','w3',?)", False, "blank workspace name", (NOW,), expect="CHECK")
check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE',?)", True, "a person is a member of a second workspace", (NOW,))
check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','Viewer',?)", False, "the same person twice in one workspace", (NOW,), expect="UNIQUE")
check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rm','Admin',?)", False, "a role outside the four", (NOW,), expect="CHECK")
check(db6, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm3','OPS','Ops again','w2')", False, "team handle twice in one workspace (any case)", expect="UNIQUE")
check(db6, "INSERT INTO Holidays(Day,Name) VALUES('2026-12-25','Christmas')", True, "a holiday in the default workspace")
check(db6, "INSERT INTO Holidays(Day,Name,WorkspaceId) VALUES('2026-12-25','Christmas','w2')", True, "the same holiday in another workspace")
check(db6, "INSERT INTO Holidays(Day,Name) VALUES('2026-12-25','Xmas')", False, "the same day twice in one workspace", expect="UNIQUE")
check(db6, "INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('tp3','Monthly','w2')", False, "template name twice in one workspace", expect="UNIQUE")
check(db6, "INSERT INTO ConnectorState(SourceSystem,BaseUrl) VALUES('Jira','https://a.example')", True, "Jira connector in the default workspace")
check(db6, "INSERT INTO ConnectorState(SourceSystem,BaseUrl,WorkspaceId) VALUES('Jira','https://b.example','w2')", True, "a second Jira connector in another workspace")
db6.execute("INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('ic1','rte',?,?)", (H('1'), NOW))
check(db6, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt,WorkspaceId) VALUES('ic2','rte',?,?,'w2')", True, "a calendar feed per workspace for the same person", (H('2'), NOW))
check(db6, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h3','Same','hooks.example.com','CfDJ8X',?,'Generic')", False, "one address is one destination on the host", (H('e'),), expect="UNIQUE")
check(db6, "UPDATE ReleaseTrains SET WorkspaceId='w2' WHERE Id='t1'", False, "move a train to another workspace", expect="cannot move to another workspace")
check(db6, "UPDATE Holidays SET WorkspaceId='w2' WHERE WorkspaceId='default'", False, "move a holiday to another workspace", expect="cannot move to another workspace")
check(db6, "UPDATE SyncAlerts SET WorkspaceId=NULL", True, "no alert rows: nothing to move")
check(db6, "UPDATE Teams SET Name='Operations' WHERE Id='tm1'", True, "edit a root row in place")
TR = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,TemplateId,ClonedFromTrainId) VALUES(?,'x','2026-12-01',?,?,?,?)"
check(db6, TR, False, "train from another workspace's template", ('t5', NOW, NOW, 'tp2', None), expect="template belongs to another workspace")
check(db6, TR, False, "train cloned from another workspace's train", ('t5', NOW, NOW, None, 't2'), expect="cloned-from train belongs to another workspace")
check(db6, TR, True, "train from its own workspace's template, cloned from its own train", ('t5', NOW, NOW, 'tp1', 't1'))
check(db6, "UPDATE ReleaseTrains SET TemplateId='tp2' WHERE Id='t5'", False, "point a train at another workspace's template", expect="template belongs to another workspace")
check(db6, TR, False, "a missing template is still a foreign-key error", ('t6', NOW, NOW, 'nope', None), expect="FOREIGN KEY")
check(db6, "UPDATE Teams SET WebhookDestinationId='h2' WHERE Id='tm1'", False, "team channel from another workspace", expect="webhook destination belongs to another workspace")
check(db6, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerTeamId) VALUES('g9','t1','CAB',9,1,'2026-10-29','tm2')", False, "gate owned by another workspace's team", expect="team belongs to another workspace")
check(db6, "UPDATE StageGates SET OwnerUserId=NULL, OwnerTeamId='tm2' WHERE Id='g1'", False, "gate handed to another workspace's team", expect="team belongs to another workspace")
check(db6, "UPDATE StageGates SET OwnerUserId=NULL, OwnerTeamId='tm1' WHERE Id='g1'", True, "gate handed to its own workspace's team")
check(db6, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerTeamId) VALUES('g9','t1','CAB',9,1,'2026-10-29','nope')", False, "a missing team is still a foreign-key error", expect="FOREIGN KEY")
check(db6, "INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerTeamId,SequenceOrder) VALUES('k9','g1','x','tm2',9)", False, "task owned by another workspace's team", expect="team belongs to another workspace")
check(db6, "INSERT INTO ChecklistTasks(Id,StageGateId,BundledProductId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('k9','g1','p9','x','rte',9)", False, "task for another train's product", expect="product belongs to another train")
check(db6, "UPDATE ChecklistTasks SET StageGateId='gw' WHERE Id='k1'", False, "task moved to another train's gate", expect="cannot move to another train")
check(db6, "UPDATE ChecklistTasks SET StageGateId='g2' WHERE Id='k1'", True, "task moved to another gate of its train")
check(db6, "UPDATE StageGates SET ReleaseTrainId='t2' WHERE Id='g2'", False, "gate moved to another train", expect="cannot move to another train")
check(db6, "UPDATE BundledProducts SET ReleaseTrainId='t2' WHERE Id='p2'", False, "product moved to another train", expect="cannot move to another train")
check(db6, "INSERT INTO RunbookSteps(Id,ReleaseTrainId,BundledProductId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s8','t1','p9','R-009','x','rte',?,5)", False, "runbook step for another train's product", (NOW,), expect="product belongs to another train")
check(db6, "INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerTeamId,PlannedStartAt,PlannedDurationMin) VALUES('s8','t1','R-009','x','tm2',?,5)", False, "runbook step owned by another workspace's team", (NOW,), expect="team belongs to another workspace")
check(db6, "INSERT INTO StepDependencies(StepId,DependsOnStepId) VALUES('s1','s9')", False, "step depends on another train's step", expect="step belongs to another train")
db6.execute("INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r9','t1','Rehearsal',?,'rte')", (NOW,))
check(db6, "INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e9','r9','s9')", False, "a run executes another train's step", expect="step belongs to another train")
check(db6, "INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e9','r9','s1')", True, "a run executes its own train's step")
check(db6, "INSERT INTO Blockers(Id,ReleaseTrainId,StageGateId,Title,Severity,RaisedAt) VALUES('b9','t1','gw','x','High',?)", False, "blocker on another train's gate", (NOW,), expect="gate belongs to another train")
check(db6, "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerTeamId) VALUES('m9','t1','UAT','2026-10-21','tm2')", False, "milestone owned by another workspace's team", expect="team belongs to another workspace")
check(db6, "INSERT INTO TemplateGates(Id,TemplateId,GateName,SequenceOrder,OffsetDays,RequiredBeforeStatus,OwnerTeamId) VALUES('tg1','tp1','CAB',1,2,'Gated','tm2')", False, "template gate owned by another workspace's team", expect="team belongs to another workspace")
check(db6, "INSERT INTO TemplateSteps(Id,TemplateId,StepCode,Section,Title,OffsetMinutes,PlannedDurationMin,OwnerTeamId) VALUES('ts1','tp2','R-1','Deploy','x',0,5,'tm2')", True, "template step owned by its own workspace's team")
check(db6, "INSERT INTO TemplateCommSchedule(Id,TemplateId,LibraryTemplateId,OffsetDays) VALUES('tc1','tp1','lib2',-28)", False, "template schedules another workspace's library template", expect="library template belongs to another workspace")
check(db6, "INSERT INTO CommTemplates(Id,ReleaseTrainId,LibraryTemplateId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct1','t1','lib2','Tminus28','All','s','b')", False, "train copies another workspace's library template", expect="library template belongs to another workspace")
db6.execute("INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct2','t2','Tminus28','All','s','b')")
check(db6, "INSERT INTO CommSchedule(Id,ReleaseTrainId,CommTemplateId,DueAt) VALUES('cs1','t1','ct2',?)", False, "train schedules another train's message", (NOW,), expect="communication template belongs to another train")
db6.execute("INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct3','t1','Tminus28','All','s','b')")
check(db6, "INSERT INTO CommDispatches(Id,CommTemplateId,Channel,WebhookDestinationId,HydratedSubject,HydratedBody,DispatchedByUserId,DispatchedAt,Outcome) VALUES('d1','ct3','Webhook','h2','s','b','rte',?,'Handed')", False, "message sent to another workspace's webhook", (NOW,), expect="webhook destination belongs to another workspace")
check(db6, "INSERT INTO FreezeOverrides(Id,FreezeWindowId,ReleaseTrainId,Reason,RequestedByUserId,ApprovedByUserId,ApprovedAt,ExpiresAt) VALUES('o9','f2','t1','Emergency payments fix for EU',?,?,?,?)", False, "override of another workspace's freeze", ('rm', 'gov1', NOW, '2026-10-30T06:00:00Z'), expect="freeze window belongs to another workspace")
check(db6, "INSERT INTO SyncAlerts(Id,ReleaseTrainId,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt,WorkspaceId) VALUES('a9','t1','Jira','NotFound','fp9','x',?,?,'w2')", False, "alert about another workspace's train", (NOW, NOW), expect="train belongs to another workspace")
check(db6, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt,WorkspaceId) VALUES('a9','Backup','BackupFailed','fp9','disk full',?,?,NULL)", True, "host-wide alert (no workspace)", (NOW, NOW))
db6.execute("INSERT INTO ExportJobs(Id,Kind,FileName,RequestedByUserId,CreatedAt,WorkspaceId) VALUES('x9','EvidencePackPdf','e.pdf','rte',?,'w2')", (NOW,))
check(db6, "INSERT INTO MetricSnapshots(ExportJobId,ReleaseTrainId,MetricKey,Value,CapturedAt) VALUES('x9','t1','lead_time',1,?)", False, "evidence pack snapshots another workspace's train", (NOW,), expect="train belongs to another workspace")
check(db6, "INSERT INTO ImportJobs(Id,Kind,ReleaseTrainId,FileName,Sha256,RowCount,Status,UploadedByUserId,CreatedAt,WorkspaceId) VALUES('i9','Tasks','t1','f.csv','x',1,'Previewed','rte',?,'w2')", False, "import into another workspace's train", (NOW,), expect="train belongs to another workspace")
check(db6, "INSERT INTO AuditEvents(OccurredAt,ReleaseTrainId,EntityType,EntityId,Action,WorkspaceId) VALUES(?,'t1','Train','t1','x','w2')", False, "audit row filed under another workspace than its train", (NOW,), expect="train belongs to another workspace")
check(db6, "INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action,WorkspaceId) VALUES(?,'User','rte','Created',NULL)", True, "host-wide audit row (accounts)", (NOW,))
db6.execute("UPDATE StageGates SET Status='InProgress', LastChangedByUserId='rte' WHERE Id='gw'")
db6.execute(certify('gw', 'rte'))
assert_true(db6.execute("SELECT WorkspaceId FROM AuditEvents WHERE EntityId='gw' AND Action='EvidenceLocked'").fetchall() == [('w2',)],
            "an audit row written by a trigger carries the train's workspace")
# Freeze lockout reads the train's own workspace: an Executing train inserted directly, a Live run, a Deploy step
db6.executescript(f"""
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CurrentStatus,CreatedAt,UpdatedAt) VALUES('t7','Hotfix','2026-10-30','Executing','{NOW}','{NOW}');
INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s7','t7','R-001','Deploy','Deploy','rte','2026-10-30T02:00:00Z',10);
INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r7','t7','Live','{NOW}','rte');
INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e7','r7','s7');
""")
check(db6, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:00:00Z' WHERE Id='e7'", True, "another workspace's freeze does not lock this train out")
db6.execute("UPDATE StepExecutions SET Status='Scheduled',ActualStartAt=NULL WHERE Id='e7'")
db6.execute("INSERT INTO FreezeWindows(Id,Name,StartsAt,EndsAt,CreatedByUserId) VALUES('f7','Year end','2026-10-01T00:00:00Z','2026-12-31T00:00:00Z','rm')")
check(db6, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:00:00Z' WHERE Id='e7'", False, "its own workspace's freeze does", expect="Freeze window")
# Role triggers read the role held in the train's workspace (REOS-105), never Users.Role: gov1 is a Governance Officer in the default workspace only,
# dev is a Viewer by Users.Role but a Governance Officer in w2, and rte is in no role in w2's sense for approving.
db6.executescript(f"""
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','gov1','Viewer','{NOW}'),('w2','dev','GovernanceOfficer','{NOW}'),('w2','gov2','RTE','{NOW}');
INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,OwnerUserId,Status,LastChangedByUserId) VALUES('gc','t2','EU Compliance','Compliance',2,2,'2026-11-28','dev','InProgress','dev');
INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder,IsCompleted,CompletedAt,CompletedByUserId) VALUES('kc','gc','EU evidence','rte',1,1,'{NOW}','rte');
INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('wv9','gc','EU regulator extension granted in writing','rte','{NOW}');
""")
check(db6, certify('gc', 'gov1'), False, "Compliance certifier who is only a Viewer in the train's workspace", expect="Governance Officers only")
check(db6, certify('gc', 'rm'), False, "Compliance certifier who is not a member of the train's workspace", expect="Governance Officers only")
check(db6, "UPDATE GateWaivers SET ApprovedByUserId='gov1',ApprovedAt=? WHERE Id='wv9'", False, "waiver approver who is a Governance Officer elsewhere only", (NOW,), expect="approved by a Governance Officer")
check(db6, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,ApprovedByUserId,RequestedAt,ApprovedAt) VALUES('wv8','gc','Inserted approved by an outsider','rte','gov2',?,?)", False, "waiver inserted pre-approved by an RTE of the workspace", (NOW,NOW), expect="approved by a Governance Officer")
check(db6, "UPDATE GateWaivers SET ApprovedByUserId='dev',ApprovedAt=? WHERE Id='wv9'", True, "waiver approved by the workspace's Governance Officer (a Viewer by Users.Role)", (NOW,))
check(db6, certify('gc', 'dev'), True, "Compliance gate certified by the workspace's Governance Officer")
check(db6, OVERRIDE, False, "freeze override approved by someone who is not a member of the train's workspace", ('o8', 'f2', 't2', 'Emergency payments fix for EU', 'gov2', 'rm', NOW, '2026-10-30T06:00:00Z'), expect="approved by a Release Manager or Governance Officer")
check(db6, OVERRIDE, False, "freeze override approved by a Viewer of the train's workspace", ('o8', 'f2', 't2', 'Emergency payments fix for EU', 'gov2', 'gov1', NOW, '2026-10-30T06:00:00Z'), expect="approved by a Release Manager or Governance Officer")
check(db6, OVERRIDE, True, "freeze override approved by the workspace's Governance Officer", ('o8', 'f2', 't2', 'Emergency payments fix for EU', 'gov2', 'dev', NOW, '2026-10-30T06:00:00Z'))
db6.execute("UPDATE WorkspaceMembers SET Role='Viewer' WHERE WorkspaceId='default' AND UserId='gov2'")
db6.execute("UPDATE StageGates SET Status='InProgress', LastChangedByUserId='gov1' WHERE Id='g2'") if db6.execute("SELECT Status FROM StageGates WHERE Id='g2'").fetchone()[0] != 'InProgress' else None
db6.execute("UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt=?,CompletedByUserId='gov1',LastChangedByUserId='gov1' WHERE Id='k2'", (NOW,))
check(db6, certify('g2', 'gov2'), False, "a Governance Officer by Users.Role whose membership is now Viewer", expect="Governance Officers only")
assert_true(db.execute("SELECT count(*), sum(CASE WHEN WorkspaceId IS NOT 'default' THEN 1 ELSE 0 END) FROM AuditEvents").fetchone()[1] == 0,
            "every audit row of the default workspace's release (service and trigger rows) is filed under it")

# ---- Release model, environments, service catalog, deployments (REOS-107, 109, 110) ----
print("\nRelease model, environments, catalog, deployments")
db7 = db_fresh()
db7.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,KeyPrefix) VALUES('w2','EU','eu','{NOW}','EU');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','euops','EU Ops','w2');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rm','ReleaseManager','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{NOW}','{NOW}','w2');
INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e1','Staging','Staging','{NOW}'),('e2','Prod EU','Production','{NOW}');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('e9','Prod','Production','{NOW}','w2');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API','{NOW}');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,WorkspaceId) VALUES('sv9','payments-api','Payments API EU','{NOW}','w2');
INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik1','CI','rk_ab12',printf('%064d',1),'{NOW}');
""")
assert_true(db7.execute("SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t1'").fetchone() == ('RLS-1',), "a train inserted without a key takes the workspace's next one")
assert_true(db7.execute("SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t2'").fetchone() == ('EU-1',), "the key uses the train's workspace prefix and counter")
db7.execute(f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t3','R2','2026-11-30','{NOW}','{NOW}')")
assert_true(db7.execute("SELECT ReleaseKey, (SELECT NextKeyNumber FROM Workspaces WHERE Id='default') FROM ReleaseTrains WHERE Id='t3'").fetchone() == ('RLS-2', 3), "keys count up")
db7.execute("DELETE FROM ReleaseTrains WHERE Id='t3'")
db7.execute(f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t4','R3','2026-11-30','{NOW}','{NOW}')")
assert_true(db7.execute("SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t4'").fetchone() == ('RLS-3',), "a deleted release's number is not reused")
check(db7, "UPDATE ReleaseTrains SET ReleaseKey='RLS-99' WHERE Id='t1'", False, "a release key never changes", expect="release key never changes")
check(db7, "UPDATE ReleaseTrains SET ReleaseKey='RLS-1' WHERE Id='t4'", False, "a release key never changes (to another's)", expect="release key never changes")
check(db7, f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey) VALUES('t5','x','2026-11-30','{NOW}','{NOW}','RLS-1')", False, "two releases with one key in a workspace", expect="UNIQUE")
check(db7, f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey,WorkspaceId) VALUES('t5','x','2026-11-30','{NOW}','{NOW}','RLS-1','w2')", True, "the same key in another workspace")
check(db7, f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey) VALUES('t6','x','2026-11-30','{NOW}','{NOW}','rls 7')", False, "a key with a space or lower case", expect="CHECK")
check(db7, "UPDATE Workspaces SET KeyPrefix='r' WHERE Id='w2'", False, "a one-letter key prefix", expect="CHECK")
check(db7, "UPDATE Workspaces SET KeyPrefix='rel' WHERE Id='w2'", False, "a lower-case key prefix", expect="CHECK")
check(db7, "UPDATE Workspaces SET KeyPrefix='EU2' WHERE Id='w2'", True, "a valid key prefix")
check(db7, "UPDATE ReleaseTrains SET OwnerUserId='rte' WHERE Id='t1'", True, "owner who is a member of the workspace")
check(db7, "UPDATE ReleaseTrains SET OwnerUserId='rte' WHERE Id='t2'", False, "owner who is not a member of the train's workspace", expect="owner is not a member of this workspace")
check(db7, "UPDATE ReleaseTrains SET OwnerTeamId='tm2' WHERE Id='t1'", False, "owning team of another workspace", expect="owning team belongs to another workspace")
check(db7, "UPDATE ReleaseTrains SET OwnerTeamId='tm1', ReleaseBranch='release/26.10', OnCallTeamId='tm1' WHERE Id='t1'", True, "team, branch and on-call team")
check(db7, "UPDATE ReleaseTrains SET OnCallUserId='rm' WHERE Id='t1'", False, "on-call a person and a team", expect="CHECK")
check(db7, "UPDATE ReleaseTrains SET OnCallTeamId=NULL, OnCallUserId='rm' WHERE Id='t1'", True, "on-call a person")
check(db7, "UPDATE ReleaseTrains SET OnCallUserId='dev' WHERE Id='t2'", False, "on-call person who is not a member of the train's workspace", expect="on-call person is not a member of this workspace")
check(db7, "UPDATE ReleaseTrains SET ReleaseBranch='  ' WHERE Id='t1'", False, "a blank release branch", expect="CHECK")
check(db7, "INSERT INTO ReleaseTypes(Id,Name) VALUES('ty1','CERT')", True, "a release type")
check(db7, "INSERT INTO ReleaseTypes(Id,Name) VALUES('ty2','cert')", False, "a release type name twice in a workspace (any case)", expect="UNIQUE")
check(db7, "INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('ty3','CERT','w2')", True, "the same type name in another workspace")
check(db7, "UPDATE ReleaseTrains SET ReleaseTypeId='ty3' WHERE Id='t1'", False, "a release of another workspace's type", expect="release type belongs to another workspace")
check(db7, "UPDATE ReleaseTrains SET ReleaseTypeId='ty1' WHERE Id='t1'", True, "a release of its workspace's type")
check(db7, "UPDATE ReleaseTypes SET WorkspaceId='w2' WHERE Id='ty1'", False, "a release type moved to another workspace", expect="cannot move to another workspace")
check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e3','Dev','Dev',?)", False, "an environment kind outside staging and production", (NOW,), expect="CHECK")
check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e3','staging','Staging',?)", False, "an environment name twice in a workspace (any case)", (NOW,), expect="UNIQUE")
check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt,ErrorRateMaxPct) VALUES('e3','UAT','Staging',?,120)", False, "an error-rate threshold over 100 %", (NOW,), expect="CHECK")
check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt,ControlWebhookDestinationId) VALUES('e3','UAT','Staging',?,'nope')", False, "a control webhook that does not exist", (NOW,), expect="FOREIGN KEY")
db7.execute("INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind,WorkspaceId) VALUES('hw2','EU hook','hooks.eu.example','CfDJ8X',printf('%064d',7),'Generic','w2')")
check(db7, "UPDATE Environments SET ControlWebhookDestinationId='hw2' WHERE Id='e1'", False, "environment control webhook of another workspace", expect="webhook destination belongs to another workspace")
check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e1')", True, "a release targets an environment")
check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e9')", False, "a release targets another workspace's environment", expect="environment belongs to another workspace")
check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e1')", False, "the same environment twice on a release", expect="UNIQUE")
check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv2','PAYMENTS-API','x',?)", False, "a service key twice in a workspace (any case)", (NOW,), expect="UNIQUE")
check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv2','pay ments','x',?)", False, "a service key with a space", (NOW,), expect="CHECK")
check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,OwnerTeamId) VALUES('sv2','card-portal','Card Portal',?,'tm2')", False, "a service owned by another workspace's team", (NOW,), expect="team belongs to another workspace")
check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,OwnerTeamId) VALUES('sv2','card-portal','Card Portal',?,'tm1')", True, "a service owned by its workspace's team", (NOW,))
check(db7, "UPDATE BundledProducts SET CatalogServiceId='sv1' WHERE Id='p1'", True, "a product linked to a service of its workspace")
check(db7, "UPDATE BundledProducts SET CatalogServiceId='sv9' WHERE Id='p2'", False, "a product linked to another workspace's service", expect="catalog service belongs to another workspace")
check(db7, "INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik2','x','rk_zz99',printf('%064d',1),?)", False, "one key hash twice", (NOW,), expect="UNIQUE")
check(db7, "INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik2','x','rk_zz99','NOTHEX',?)", False, "a key hash that is not 64 hex characters", (NOW,), expect="CHECK")
check(db7, "UPDATE IngestKeys SET RevokedAt=? WHERE Id='ik1'", False, "revoked without saying by whom", (NOW,), expect="CHECK")
check(db7, "UPDATE IngestKeys SET RevokedAt=?, RevokedByUserId='rte' WHERE Id='ik1'", True, "a key revoked by a person", (NOW,))
check(db7, "UPDATE IngestKeys SET WorkspaceId='w2' WHERE Id='ik1'", False, "a key moved to another workspace", expect="cannot move to another workspace")

# REOS-162 / REOS-163: API tokens and idempotency keys
TK = "INSERT INTO ApiTokens(Id,Name,TokenPrefix,TokenSha256,Scopes,OwnerUserId,CreatedAt{x}) VALUES('{i}','CI','rt_ab12',printf('%064d',{h}),'{sc}','{o}',?{v})"
def tk(i, h, sc="read", o="rte", x="", v=""): return TK.format(i=i, h=h, sc=sc, o=o, x=x, v=v)
check(db7, tk('at1', 1, 'read,write'), True, "an API token for a member of the workspace", (NOW,))
check(db7, tk('at2', 1), False, "one token hash twice", (NOW,), expect="UNIQUE")
check(db7, "INSERT INTO ApiTokens(Id,Name,TokenPrefix,TokenSha256,Scopes,OwnerUserId,CreatedAt) VALUES('at2','x','rt_zz99','NOTHEX','read','rte',?)", False, "a token hash that is not 64 hex characters", (NOW,), expect="CHECK")
check(db7, tk('at2', 2, ''), False, "a token with no scope", (NOW,), expect="CHECK")
check(db7, tk('at2', 2, 'read,'), False, "a scope list with a trailing comma", (NOW,), expect="CHECK")
check(db7, tk('at2', 2, 'read,,write'), False, "a scope list with an empty item", (NOW,), expect="CHECK")
check(db7, tk('at2', 2, 'Read'), False, "a scope in capitals", (NOW,), expect="CHECK")
check(db7, tk('at2', 2, 'read', 'nobody'), False, "a token owned by a person who does not exist", (NOW,), expect="not a member of this workspace")
check(db7, "INSERT INTO ApiTokens(Id,Name,TokenPrefix,TokenSha256,Scopes,OwnerUserId,CreatedAt,WorkspaceId) VALUES('at2','x','rt_zz99',printf('%064d',2),'read','rm',?,'w2')", True, "a token in a workspace its owner belongs to (rm is a member of w2)", (NOW,))
check(db7, "INSERT INTO ApiTokens(Id,Name,TokenPrefix,TokenSha256,Scopes,OwnerUserId,CreatedAt,WorkspaceId) VALUES('at3','x','rt_zz98',printf('%064d',3),'read','dev',?,'w2')", False, "a token whose owner is not a member of its workspace", (NOW,), expect="not a member of this workspace")
check(db7, tk('at3', 3, 'read', 'rte', ",ExpiresAt", ",'2026-01-01T00:00:00Z'"), False, "a token that expires before it was made", (NOW,), expect="CHECK")
check(db7, "UPDATE ApiTokens SET RevokedAt=? WHERE Id='at1'", False, "a token revoked without saying by whom", (NOW,), expect="CHECK")
check(db7, "UPDATE ApiTokens SET OwnerUserId='dev' WHERE Id='at2'", False, "a token handed to someone who is not a member of its workspace", expect="not a member of this workspace")
check(db7, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','gov2','RTE',?)", True, "(setup) a second member of w2", (NOW,))
check(db7, "UPDATE ApiTokens SET OwnerUserId='gov2' WHERE Id='at2'", True, "a token handed to another member (rotation by someone else)")
check(db7, "UPDATE ApiTokens SET WorkspaceId='default' WHERE Id='at2'", False, "a token moved to another workspace", expect="cannot move to another workspace")
check(db7, "UPDATE ApiTokens SET RevokedAt=?, RevokedByUserId='rte' WHERE Id='at1'", True, "a token revoked by a person", (NOW,))
IK = "INSERT INTO IdempotencyKeys(Id,ApiTokenId,KeyValue,RequestSha256,CreatedAt,ExpiresAt{x}) VALUES('{i}','{t}','{k}',printf('%064d',{h}),?,'2026-10-21T14:00:00Z'{v})"
check(db7, IK.format(i='ik9', t='at1', k='abc', h=1, x='', v=''), True, "an idempotency key, still running (no result yet)", (NOW,))
check(db7, IK.format(i='ik8', t='at1', k='abc', h=2, x='', v=''), False, "the same key twice for one token", (NOW,), expect="UNIQUE")
check(db7, IK.format(i='ik8', t='at2', k='abc', h=2, x='', v=''), False, "a key whose token is in another workspace", (NOW,), expect="belongs to another workspace")
check(db7, IK.format(i='ik8', t='at2', k='abc', h=2, x=',WorkspaceId', v=",'w2'"), True, "the same key text for another token", (NOW,))
check(db7, IK.format(i='ik7', t='at1', k='', h=3, x='', v=''), False, "an empty idempotency key", (NOW,), expect="CHECK")
check(db7, IK.format(i='ik7', t='at1', k='x', h=3, x=',StatusCode', v=',200'), False, "a status without a stored body", (NOW,), expect="CHECK")
check(db7, "UPDATE IdempotencyKeys SET StatusCode=201, ResponseBody='{}' WHERE Id='ik9'", True, "the first request's result is stored")
check(db7, "UPDATE IdempotencyKeys SET StatusCode=99, ResponseBody='{}' WHERE Id='ik9'", False, "a status that is not an HTTP status", expect="CHECK")
check(db7, "UPDATE IdempotencyKeys SET WorkspaceId='w2' WHERE Id='ik9'", False, "an idempotency key moved to another workspace", expect="cannot move to another workspace")
check(db7, "DELETE FROM ApiTokens WHERE Id='at1'", True, "deleting a token removes its idempotency keys")
assert_true(db7.execute("SELECT COUNT(*) FROM IdempotencyKeys WHERE ApiTokenId='at1'").fetchone() == (0,), "no idempotency key outlives its token")
DEP = "INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,RunId,ReleaseVersion,Strategy,CanarySteps,State,StartedAt,FinishedAt,CreatedAt,UpdatedAt,WorkspaceId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)"
def dep(id, ext='ci-1', svc='sv1', env='e1', train='t1', run=None, ver='4.5.0', strat='Rolling', steps=None, state='Queued', started=None, finished=None, ws='default'):
    return (id, ext, svc, env, train, run, ver, strat, steps, state, started, finished, NOW, NOW, ws)
check(db7, DEP, True, "a deployment of a service to an environment for a release", dep('d1'))
check(db7, DEP, False, "the same external id twice in a workspace", dep('d2'), expect="UNIQUE")
check(db7, DEP, True, "the same external id in another workspace", dep('d2', svc='sv9', env='e9', train='t2', ws='w2'))
check(db7, DEP, False, "a deployment of another workspace's service", dep('d3', ext='ci-3', svc='sv9'), expect="service belongs to another workspace")
check(db7, DEP, False, "a deployment to another workspace's environment", dep('d3', ext='ci-3', env='e9'), expect="environment belongs to another workspace")
check(db7, DEP, False, "a deployment for another workspace's release", dep('d3', ext='ci-3', train='t2'), expect="train belongs to another workspace")
check(db7, DEP, False, "an unknown strategy", dep('d3', ext='ci-3', strat='BlueGreen'), expect="CHECK")
check(db7, DEP, False, "canary steps on a rolling deployment", dep('d3', ext='ci-3', steps='[5,50,100]'), expect="CHECK")
check(db7, DEP, False, "canary steps that are not JSON", dep('d3', ext='ci-3', strat='Canary', steps='5,50'), expect="CHECK")
check(db7, DEP, True, "canary steps as a JSON array", dep('d3', ext='ci-3', strat='Canary', steps='[5,50,100]'))
check(db7, DEP, False, "running without a start time", dep('d4', ext='ci-4', state='Running'), expect="CHECK")
check(db7, DEP, False, "finished without a finish time", dep('d4', ext='ci-4', state='Successful', started=NOW), expect="CHECK")
check(db7, DEP, False, "a finish time on a queued deployment", dep('d4', ext='ci-4', finished=NOW), expect="CHECK")
check(db7, "UPDATE Deployments SET TrafficPercent=101 WHERE Id='d1'", False, "traffic over 100 %", expect="CHECK")
check(db7, "UPDATE Deployments SET State='Successful', StartedAt=?, FinishedAt=? WHERE Id='d1'", False, "queued straight to successful", (NOW, NOW), expect="Illegal deployment state transition")
check(db7, "UPDATE Deployments SET State='Running', StartedAt=? WHERE Id='d1'", True, "queued to running", (NOW,))
check(db7, "UPDATE Deployments SET State='Paused' WHERE Id='d1'", True, "running to paused")
check(db7, "UPDATE Deployments SET State='Successful', FinishedAt=? WHERE Id='d1'", False, "paused straight to successful", (NOW,), expect="Illegal deployment state transition")
check(db7, "UPDATE Deployments SET State='Running' WHERE Id='d1'", True, "paused back to running")
check(db7, "UPDATE Deployments SET State='Successful', FinishedAt=? WHERE Id='d1'", True, "running to successful", (NOW,))
check(db7, "UPDATE Deployments SET State='Running', FinishedAt=NULL WHERE Id='d1'", False, "successful back to running", expect="Illegal deployment state transition")
check(db7, "UPDATE Deployments SET State='RolledBack' WHERE Id='d1'", True, "successful to rolled back (the finish time stays)")
check(db7, "UPDATE Deployments SET State='Failed' WHERE Id='d1'", False, "rolled back is final", expect="Illegal deployment state transition")
check(db7, "UPDATE Deployments SET EnvironmentId='e2' WHERE Id='d1'", False, "a deployment moved to another environment", expect="keeps its external id, service and environment")
check(db7, "UPDATE Deployments SET ReleaseTrainId='t2' WHERE Id='d1'", False, "a deployment linked to another workspace's release", expect="train belongs to another workspace")
db7.execute("INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r1','t4','Rehearsal',?,'rte')", (NOW,))
check(db7, "UPDATE Deployments SET RunId='r1' WHERE Id='d3'", False, "a deployment linked to a run of another release", expect="run belongs to another train")
check(db7, "UPDATE Deployments SET ReleaseTrainId='t4', RunId='r1' WHERE Id='d3'", True, "a deployment linked to a release and its run")
check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message,ExternalId) VALUES('d3',?,?,'Info','Canary at 5 %','e-1')", True, "a deployment event", (NOW, NOW))
check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message,ExternalId) VALUES('d3',?,?,'Info','again','e-1')", False, "an event id twice on a deployment", (NOW, NOW), expect="UNIQUE")
check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Info','no id')", True, "an event without an id", (NOW, NOW))
check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Debug','x')", False, "an event level outside the three", (NOW, NOW), expect="CHECK")
check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Info','')", False, "an empty event message", (NOW, NOW), expect="CHECK")
check(db7, "UPDATE DeploymentEvents SET Message='edited' WHERE Id=1", False, "an event edited", expect="append-only")
check(db7, "DELETE FROM Deployments WHERE Id='d3'", True, "deleting a deployment removes its events with it")
assert_true(db7.execute("SELECT count(*) FROM DeploymentEvents").fetchone() == (0,), "no orphan events")

# ---- Telemetry, deployment control, approvals and the audit chain (REOS-111, 112, 113, 114) ----
print("\nTelemetry, deployment control, approvals, audit chain")
db8 = db_fresh()
db8.executescript("""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','sec','Security');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','eusec','EU Security','w2');
INSERT INTO TeamMembers(TeamId,UserId) VALUES('tm1','dev'),('tm1','gov1');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rm','ReleaseManager','2026-10-20T14:00:00Z');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z','w2');
INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e1','Staging','Staging','2026-10-20T14:00:00Z'),('e2','Prod','Production','2026-10-20T14:00:00Z');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('e9','Prod EU','Production','2026-10-20T14:00:00Z','w2');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API','2026-10-20T14:00:00Z');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,WorkspaceId) VALUES('sv9','payments-api','Payments API EU','2026-10-20T14:00:00Z','w2');
INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,CreatedAt,UpdatedAt) VALUES('d1','ci-1','sv1','e2','t1','4.5.0','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z');
INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,ReleaseVersion,CreatedAt,UpdatedAt,WorkspaceId) VALUES('d9','ci-9','sv9','e9','t2','4.5.0','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z','w2');
UPDATE ReleaseTrains SET OwnerUserId='rm' WHERE Id='t1';
""")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct,LatencyP95Ms) VALUES('d1','Canary','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.2,120)", True, "a metric sample")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Canary','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.3)", False, "the same sample twice (deployment, series, time)", expect="UNIQUE")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Stable','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.1)", True, "the same time in the other series")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z')", False, "a sample with no metric at all", expect="CHECK")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',120)", False, "an error rate over 100 %", expect="CHECK")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,LatencyP95Ms) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',-1)", False, "a negative latency", expect="CHECK")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Beta','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',1)", False, "a series outside canary and stable", expect="CHECK")
check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct,WorkspaceId) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',1,'w2')", False, "a sample filed under another workspace than its deployment", expect="deployment belongs to another workspace")
check(db8, "UPDATE MetricSamples SET WorkspaceId='w2' WHERE Id=1", False, "a sample moved to another workspace", expect="cannot move to another workspace")
check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples,ErrorRateAvgPct,ErrorRateMaxPct) VALUES('d1','Canary','2026-09-01T10:00:00Z',120,0.2,0.9)", True, "an hourly rollup")
check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples) VALUES('d1','Canary','2026-09-01T10:00:00Z',1)", False, "a rollup bucket twice", expect="UNIQUE")
check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples) VALUES('d1','Stable','2026-09-01T10:00:00Z',0)", False, "a rollup of no samples", expect="CHECK")
check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples,WorkspaceId) VALUES('d1','Stable','2026-09-01T10:00:00Z',1,'w2')", False, "a rollup filed under another workspace than its deployment", expect="deployment belongs to another workspace")
check(db8, "UPDATE Environments SET ThresholdForSeconds=-1 WHERE Id='e2'", False, "a threshold duration below zero", expect="CHECK")
check(db8, "UPDATE Environments SET CanaryObservationSeconds=5 WHERE Id='e2'", False, "a canary observation window under 30 seconds", expect="CHECK")
check(db8, "UPDATE Environments SET ThresholdForSeconds=120, CanaryObservationSeconds=300 WHERE Id='e2'", True, "a threshold duration and observation window")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b1','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9)", True, "a threshold breach, watching")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b2','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9)", False, "a second open breach of one metric in one series", expect="UNIQUE")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b3','d1','Canary','LatencyP95',300,120,'2026-10-20T14:00:00Z',410,410)", True, "an open breach of another metric")
check(db8, "UPDATE ThresholdBreaches SET ConfirmedAt='2026-10-20T14:02:00Z' WHERE Id='b1'", False, "a breach confirmed without a detection time", expect="CHECK")
check(db8, "UPDATE ThresholdBreaches SET ConfirmedAt='2026-10-20T14:02:00Z', DetectedAt='2026-10-20T14:02:01Z' WHERE Id='b1'", True, "a breach confirmed")
check(db8, "UPDATE ThresholdBreaches SET ResolvedAt='2026-10-20T13:00:00Z' WHERE Id='b1'", False, "a breach resolved before it started", expect="CHECK")
check(db8, "UPDATE ThresholdBreaches SET ResolvedAt='2026-10-20T14:05:00Z' WHERE Id='b1'", True, "a breach resolved")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b2','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:10:00Z',0.9,0.9)", True, "a new breach once the earlier one is resolved")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue,WorkspaceId) VALUES('b8','d1','Stable','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9,'w2')", False, "a breach filed under another workspace than its deployment", expect="deployment belongs to another workspace")
check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue,WorkspaceId) VALUES('b9','d9','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9,'w2')", True, "a breach of the other workspace's deployment")
check(db8, "UPDATE ThresholdBreaches SET WorkspaceId='w2' WHERE Id='b2'", False, "a breach moved to another workspace", expect="cannot move to another workspace")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Reason) VALUES('ca1','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','Error rate is climbing')", True, "a manual pause call")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt) VALUES('ca2','d1','Pause','Manual','2026-10-20T14:00:00Z')", False, "a manual call with nobody who asked", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt) VALUES('ca2','d1','Rollback','Automatic','rte','2026-10-20T14:00:00Z')", False, "an automatic call that names a person", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt) VALUES('ca2','d1','Abort','Manual','rte','2026-10-20T14:00:00Z')", False, "a control action outside pause, resume, promote and rollback", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Status,CompletedAt) VALUES('ca2','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','Failed','2026-10-20T14:00:00Z')", False, "a failed call without its error", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,CompletedAt) VALUES('ca2','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", False, "a pending call that has a completion time", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Status,CompletedAt,ErrorMessage,HttpStatus) VALUES('ca3','d1','Resume','Manual','rte','2026-10-20T14:00:00Z','Failed','2026-10-20T14:00:00Z','HTTP 503',503)", True, "a failed call with its error")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,BreachId) VALUES('ca2','d1','Rollback','Manual','rte','2026-10-20T14:00:00Z','b2')", False, "a breach named on a manual call", expect="CHECK")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca4','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b2')", True, "an automatic rollback for a breach")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca5','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b2')", False, "a second automatic rollback for the same breach", expect="UNIQUE")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca5','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b9')", False, "an automatic rollback naming another deployment's breach", expect="breach belongs to another deployment")
check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,WorkspaceId) VALUES('ca5','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','w2')", False, "a control action filed under another workspace than its deployment", expect="deployment belongs to another workspace")
check(db8, "UPDATE DeploymentControlActions SET WorkspaceId='w2' WHERE Id='ca1'", False, "a control action moved to another workspace", expect="cannot move to another workspace")
check(db8, "UPDATE Deployments SET AutoRollbackArmedAt='2026-10-20T14:00:00Z', StepStartedAt='2026-10-20T14:00:00Z' WHERE Id='d1'", True, "a deployment armed for automatic rollback")
db8.executescript("""
INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r1','t1','Rehearsal','2026-10-20T14:00:00Z','rte');
INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('x1','r1','s1'),('x2','r1','s2');
""")
check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PauseReason='Hold for the incident' WHERE Id='r1'", False, "a run paused with nobody who paused it", expect="CHECK")
check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte' WHERE Id='r1'", False, "a run paused without a reason", expect="CHECK")
check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte', PauseReason='Hold for the incident' WHERE Id='r1'", True, "a run paused")
check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x1'", False, "a step started in a paused run", expect="run is paused")
check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x2'", False, "a second step started in a paused run", expect="run is paused")
check(db8, "UPDATE StepExecutions SET Status='Skipped', Note='not needed' WHERE Id='x2'", True, "a step skipped in a paused run (not a start)")
check(db8, "UPDATE RunbookRuns SET PausedAt=NULL, PausedByUserId=NULL, PauseReason=NULL WHERE Id='r1'", True, "a run resumed")
check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x1'", True, "a step started once the run is resumed")
check(db8, "UPDATE RunbookRuns SET EndedAt='2026-10-20T14:00:00Z', Outcome='Aborted', PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte', PauseReason='x' WHERE Id='r1'", False, "a run that has ended and is still paused", expect="CHECK")
db8.executescript("""
INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES
 ('wv1','g1','This gate cannot be met before the freeze','gov2','2026-10-20T14:00:00Z'),('wv2','g1','This gate cannot be met before the freeze','rte','2026-10-20T14:00:00Z'),('wv3','g1','This gate cannot be met before the freeze','rte','2026-10-20T14:00:00Z');
""")
check(db8, "UPDATE GateWaivers SET DeclinedByUserId='rm', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='No' WHERE Id='wv2'", False, "a waiver declined by a Release Manager", expect="declined by a Governance Officer")
check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov2', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='Withdrawn' WHERE Id='wv1'", False, "a waiver declined by the person who asked for it", expect="two distinct people")
check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov1', DeclinedAt='2026-10-20T14:00:00Z' WHERE Id='wv2'", False, "a waiver declined without a note", expect="CHECK")
check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov1', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='The risk is not covered' WHERE Id='wv2'", True, "a waiver declined with a note")
check(db8, "UPDATE GateWaivers SET ApprovedByUserId='gov1', ApprovedAt='2026-10-20T14:00:00Z' WHERE Id='wv2'", False, "a declined waiver approved", expect="approved or declined")
check(db8, "UPDATE GateWaivers SET ApprovedByUserId='gov1', ApprovedAt='2026-10-20T14:00:00Z' WHERE Id='wv3'", True, "a waiver approved")
check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov2', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='Changed my mind' WHERE Id='wv3'", False, "an approved waiver declined", expect="approved or declined")
check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al1','Deployment','ControlFailed','fp1','The rollback call failed','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", True, "an alert from the deployment side")
check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al2','Audit','IntegrityFailed','fp2','Audit row 5 does not verify','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", True, "an alert from the audit chain")
check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al3','Telemetry','RetentionFailed','fp3','Summarising failed','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", True, "an alert from telemetry retention")
check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al4','Pager','ControlFailed','fp4','x','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", False, "an alert from a source that does not exist", expect="CHECK")
check(db8, "INSERT INTO ApprovalPolicies(Id,Name,EnvironmentKind,MinRiskTier,RequireGatesCertified,CreatedAt) VALUES('pol1','Production','Production','High',1,'2026-10-20T14:00:00Z')", True, "an approval policy")
check(db8, "INSERT INTO ApprovalPolicies(Id,Name,CreatedAt) VALUES('pol2','production','2026-10-20T14:00:00Z')", False, "a policy name twice in a workspace (any case)", expect="UNIQUE")
check(db8, "INSERT INTO ApprovalPolicies(Id,Name,CreatedAt,WorkspaceId) VALUES('pol9','Production','2026-10-20T14:00:00Z','w2')", True, "the same policy name in another workspace")
check(db8, "INSERT INTO ApprovalPolicies(Id,Name,EnvironmentKind,CreatedAt) VALUES('pol2','Dev','Dev','2026-10-20T14:00:00Z')", False, "a policy for an environment kind that does not exist", expect="CHECK")
check(db8, "INSERT INTO ApprovalPolicies(Id,Name,MinRiskTier,CreatedAt) VALUES('pol2','Risky','Severe','2026-10-20T14:00:00Z')", False, "a policy for a risk tier that does not exist", expect="CHECK")
check(db8, "UPDATE ApprovalPolicies SET WorkspaceId='w2' WHERE Id='pol1'", False, "a policy moved to another workspace", expect="cannot move to another workspace")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours,SortOrder) VALUES('rq1','pol1','Security reviewer','Team','tm1',24,1)", True, "a policy seat for a team")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,DueHours,SortOrder) VALUES('rq2','pol1','Release owner','ReleaseOwner',24,2)", True, "a policy seat for the release owner")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours,SortOrder) VALUES('rq3','pol1','SRE approver','WorkspaceRole','RTE',8,3)", True, "a policy seat for a workspace role")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','EU security','Team','tm2')", False, "a policy seat for another workspace's team", expect="team belongs to another workspace")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','SRE','WorkspaceRole','SRE')", False, "a policy seat for a role that does not exist", expect="CHECK")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','Owner again','ReleaseOwner','rm')", False, "a release owner seat that names a value", expect="CHECK")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours) VALUES('rq4','pol1','Quick','WorkspaceRole','RTE',0)", False, "a policy seat due in 0 hours", expect="CHECK")
check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','sre approver','WorkspaceRole','RTE')", False, "a seat label twice in a policy (any case)", expect="UNIQUE")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,Status,RequestedByUserId,RequestedAt,DueAt) VALUES('ap0','t1','e2','Approved','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", False, "an approval that is approved without a decision time", expect="CHECK")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap1','t1','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", True, "an approval requested for a release and environment")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap2','t1','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", False, "a second open approval for the same release and environment", expect="UNIQUE")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap2','t1','e1','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", True, "an open approval for the same release in another environment")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap3','t1','e9','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", False, "an approval for another workspace's environment", expect="environment belongs to another workspace")
check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap3','t2','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", False, "an approval for another workspace's release", expect="train belongs to another workspace")
check(db8, "UPDATE Approvals SET EnvironmentId='e1' WHERE Id='ap1'", False, "an approval moved to another environment", expect="keeps its release and environment")
db8.executescript("""
INSERT INTO ApprovalDecisions(Id,ApprovalId,Label,EligibleKind,EligibleValue,DueAt) VALUES
 ('dc1','ap1','Security reviewer','Team','tm1','2026-10-21T14:00:00Z'),('dc2','ap1','Release owner','ReleaseOwner',NULL,'2026-10-21T14:00:00Z'),
 ('dc3','ap1','SRE approver','WorkspaceRole','RTE','2026-10-20T22:00:00Z'),('dc4','ap1','Second reviewer','Team','tm1','2026-10-21T14:00:00Z');
""")
check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", False, "Request changes without a note", expect="CHECK")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", False, "a decision that names no decider", expect="Not an eligible approver")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", False, "an approval by a workspace member who does not hold the seat", expect="Not an eligible approver")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='gov2', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc3'", False, "an approval by the person who requested the change", expect="you cannot approve a change you requested")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rm', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", False, "the release owner approving a Production seat that is not theirs", expect="release owner approves only the release owner seat")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rm', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc2'", True, "the release owner approving the release owner seat")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", True, "a team member approving the security seat")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc4'", False, "one person approving a second seat of a Production change", expect="two seats on a Production change")
check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z', Note='Changed my mind' WHERE Id='dc1'", False, "a decision changed once made", expect="A decision is final")
check(db8, "UPDATE Approvals SET Status='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='ap1'", False, "an approval approved while seats are open", expect="Every required approver must approve first")
check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z', Note='Rollback plan is missing' WHERE Id='dc3'", True, "Request changes with a note")
check(db8, "UPDATE Approvals SET Status='ChangesRequested', Version=Version+1 WHERE Id='ap1'", True, "the approval marked as changes requested")
check(db8, "UPDATE ApprovalDecisions SET Decision=NULL, DecidedByUserId=NULL, DecidedAt=NULL, Note=NULL WHERE Id='dc3'", True, "a seat reset for a new round")
check(db8, "UPDATE Approvals SET Status='Pending', Round=2 WHERE Id='ap1'", True, "the approval back to pending for the new round")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='gov1', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc4'", True, "a second team member approving the other team seat")
check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc3'", True, "the SRE seat approved by an RTE who did not request it")
check(db8, "UPDATE Approvals SET Status='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='ap1'", True, "the approval approved once every seat has")
check(db8, "UPDATE Approvals SET Status='Pending', DecidedAt=NULL WHERE Id='ap1'", False, "an approved approval reopened", expect="final")
check(db8, "UPDATE ApprovalDecisions SET Note='late edit' WHERE Id='dc1'", False, "a decision changed after the approval closed", expect="The approval is closed")
db8.executescript("""
INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action,WorkspaceId) VALUES ('2026-10-20T14:00:00Z','Train','t1','Probe','default'),('2026-10-20T14:00:00Z','Train','t1','Probe2','default');
""")
check(db8, "UPDATE AuditEvents SET Hash=printf('%064d',1) WHERE Action='Probe'", False, "a hash without the previous hash", expect="append-only")
check(db8, "UPDATE AuditEvents SET PrevHash='xyz', Hash=printf('%064d',1) WHERE Action='Probe'", False, "a hash that is not 64 hex characters", expect="CHECK")
check(db8, "UPDATE AuditEvents SET Action='Edited' WHERE Action='Probe'", False, "an audit row edited", expect="append-only")
check(db8, "UPDATE AuditEvents SET Action='Edited', PrevHash=printf('%064d',0), Hash=printf('%064d',1) WHERE Action='Probe'", False, "an audit row edited while it is sealed", expect="append-only")
check(db8, "UPDATE AuditEvents SET PrevHash=printf('%064d',0), Hash=printf('%064d',1) WHERE Action='Probe'", True, "an audit row sealed once")
check(db8, "UPDATE AuditEvents SET PrevHash=printf('%064d',0), Hash=printf('%064d',2) WHERE Action='Probe'", False, "a sealed audit row sealed again", expect="append-only")
check(db8, "UPDATE AuditEvents SET PrevHash=NULL, Hash=NULL WHERE Action='Probe'", False, "a sealed audit row's hash cleared", expect="append-only")
check(db8, "DELETE FROM AuditEvents WHERE Action='Probe'", False, "a sealed audit row deleted", expect="append-only")
check(db8, "DELETE FROM AuditEvents WHERE Action='Probe2'", False, "an unsealed audit row deleted", expect="append-only")
check(db8, "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('default',1,printf('%064d',1),1,'2026-10-20T14:00:00Z')", True, "the audit chain's head recorded")
check(db8, "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('default',2,printf('%064d',2),2,'2026-10-20T14:00:00Z')", False, "a chain head twice", expect="UNIQUE")
check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Verified' WHERE ChainId='default'", False, "a verification status without its time", expect="CHECK")
check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Maybe', VerifiedAt='2026-10-20T14:00:00Z' WHERE ChainId='default'", False, "a verification status that is neither verified nor failed", expect="CHECK")
check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Failed', VerifiedAt='2026-10-20T14:00:00Z', FirstBadId=1, FirstBadReason='Row 1 does not verify' WHERE ChainId='default'", True, "a verification recorded")

# ---- Release types (REOS-116, D46, D48): a type on every release once the workspace has types; a Beta type carries a number 1 to 3 ----
db9 = db_fresh()
db9.executescript("""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z');
""")
T = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseTypeId,BetaNumber,WorkspaceId) VALUES(?,?,'2026-11-30',?,?,?,?,?)"
check(db9, T, True, "a release in a workspace with no types needs none yet", ('n1', 'x', NOW, NOW, None, None, 'default'))
db9.execute("INSERT INTO ReleaseTypes(Id,Name,SortOrder,IsBeta) VALUES('tyB','Beta',10,1),('tyC','CERT',20,0),('tyP','Production',40,0)")
db9.execute("INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('tyX','Production','w2')")
check(db9, T, False, "a release created without a type once the workspace has types", ('n2', 'x', NOW, NOW, None, None, 'default'), expect="needs a release type")
check(db9, T, True, "a release created with the type of its own workspace", ('n3', 'x', NOW, NOW, 'tyX', None, 'w2'))
db9.execute("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','NoTypes','notypes','2026-10-20T14:00:00Z')")
check(db9, T, True, "a release in a workspace that still has no types", ('n4', 'x', NOW, NOW, None, None, 'w3'))
check(db9, T, True, "a Production release", ('n5', 'x', NOW, NOW, 'tyP', None, 'default'))
check(db9, T, False, "a Production release with a Beta number", ('n6', 'x', NOW, NOW, 'tyP', 2, 'default'), expect="Only a Beta release carries a Beta number")
check(db9, T, False, "a Beta release without its number", ('n7', 'x', NOW, NOW, 'tyB', None, 'default'), expect="needs its number")
check(db9, T, False, "a Beta release numbered 4", ('n8', 'x', NOW, NOW, 'tyB', 4, 'default'), expect="CHECK")
check(db9, T, False, "a Beta release numbered 0", ('n9', 'x', NOW, NOW, 'tyB', 0, 'default'), expect="CHECK")
check(db9, T, True, "Beta 1", ('b1', 'x', NOW, NOW, 'tyB', 1, 'default'))
check(db9, T, True, "Beta 3", ('b3', 'x', NOW, NOW, 'tyB', 3, 'default'))
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId=NULL WHERE Id='n5'", False, "a release that loses its type", expect="cannot lose its release type")
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyC' WHERE Id='b1'", False, "a Beta release changed to CERT with its number kept", expect="Only a Beta release carries a Beta number")
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyC', BetaNumber=NULL WHERE Id='b1'", True, "a Beta release changed to CERT with the number cleared")
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyB' WHERE Id='b1'", False, "a release changed to Beta without a number", expect="needs its number")
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyB', BetaNumber=2 WHERE Id='b1'", True, "a release changed to Beta 2")
check(db9, "UPDATE ReleaseTrains SET BetaNumber=NULL WHERE Id='b3'", False, "a Beta release's number cleared", expect="needs its number")
check(db9, "UPDATE ReleaseTrains SET BetaNumber=2 WHERE Id='n5'", False, "a number set on a Production release", expect="Only a Beta release carries a Beta number")
check(db9, "UPDATE ReleaseTrains SET Title='renamed' WHERE Id='n1'", True, "a release that predates types edited in another field")
check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyP' WHERE Id='n1'", True, "a release that predates types given its type")
check(db9, "UPDATE ReleaseTypes SET IsBeta=1 WHERE Id='tyP'", False, "a type in use made a Beta type", expect="cannot become or stop being a Beta type")
check(db9, "UPDATE ReleaseTypes SET IsBeta=0 WHERE Id='tyB'", False, "a Beta type in use stops being one", expect="cannot become or stop being a Beta type")
check(db9, "INSERT INTO ReleaseTypes(Id,Name,IsBeta) VALUES('tyD','Spare',1)", True, "a Beta type with no releases")
check(db9, "UPDATE ReleaseTypes SET IsBeta=0 WHERE Id='tyD'", True, "an unused type stops being a Beta type")
check(db9, "INSERT INTO ReleaseTypes(Id,Name,IsBeta) VALUES('tyE','Odd',2)", False, "a Beta flag that is not 0 or 1", expect="CHECK")

# ---- Versions (REOS-117, RT2, D48): a version groups the releases of one product version; one release per type (and Beta number) in it ----
db11 = db_fresh()
db11.executescript("""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z');
INSERT INTO ReleaseTypes(Id,Name,SortOrder,IsBeta) VALUES('tyB','Beta',10,1),('tyC','CERT',20,0),('tyP','Production',40,0);
INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('tyX','Production','w2');
""")
V = "INSERT INTO ReleaseVersions(Id,Name,CreatedAt,WorkspaceId) VALUES(?,?,?,?)"
check(db11, V, True, "a version", ('v1', 'Orion 5.2', NOW, 'default'))
check(db11, V, False, "a version name twice in a workspace (any case)", ('v2', 'ORION 5.2', NOW, 'default'), expect="UNIQUE")
check(db11, V, True, "the same version name in another workspace", ('v3', 'Orion 5.2', NOW, 'w2'))
check(db11, V, False, "a blank version name", ('v4', '  ', NOW, 'default'), expect="CHECK")
check(db11, "UPDATE ReleaseVersions SET WorkspaceId='w2' WHERE Id='v1'", False, "a version moved to another workspace", expect="cannot move to another workspace")
T = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseTypeId,BetaNumber,ReleaseVersionId,WorkspaceId,CurrentStatus) VALUES(?,?,'2026-11-30',?,?,?,?,?,?,?)"
check(db11, T, True, "Beta 1 of a version", ('r1', 'a', NOW, NOW, 'tyB', 1, 'v1', 'default', 'Planning'))
check(db11, T, True, "Beta 2 of the same version", ('r2', 'b', NOW, NOW, 'tyB', 2, 'v1', 'default', 'Planning'))
check(db11, T, True, "CERT of the same version", ('r3', 'c', NOW, NOW, 'tyC', None, 'v1', 'default', 'Planning'))
check(db11, T, False, "a second Beta 1 in the same version", ('r4', 'd', NOW, NOW, 'tyB', 1, 'v1', 'default', 'Planning'), expect="UNIQUE")
check(db11, T, False, "a second CERT in the same version", ('r4', 'd', NOW, NOW, 'tyC', None, 'v1', 'default', 'Gated'), expect="UNIQUE")
check(db11, T, True, "a CERT outside any version", ('r5', 'e', NOW, NOW, 'tyC', None, None, 'default', 'Planning'))
check(db11, T, True, "another CERT outside any version", ('r6', 'f', NOW, NOW, 'tyC', None, None, 'default', 'Planning'))
check(db11, T, False, "a release in a version without a type", ('r7', 'g', NOW, NOW, None, None, 'v1', 'default', 'Planning'), expect="needs a release type")
check(db11, T, False, "a release in another workspace's version", ('r8', 'h', NOW, NOW, 'tyX', None, 'v1', 'w2', 'Planning'), expect="version belongs to another workspace")
check(db11, "UPDATE ReleaseTrains SET CurrentStatus='Aborted', ActualEndAt=NULL WHERE Id='r3'", True, "a release in a version aborted")
check(db11, T, True, "a new CERT once the first one was aborted", ('r9', 'i', NOW, NOW, 'tyC', None, 'v1', 'default', 'Planning'))
check(db11, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r5'", False, "a second live CERT linked into the version", expect="UNIQUE")
check(db11, "UPDATE ReleaseTrains SET ReleaseVersionId='v3' WHERE Id='r5'", False, "a release linked to another workspace's version", expect="version belongs to another workspace")
check(db11, "UPDATE ReleaseTrains SET ReleaseVersionId=NULL WHERE Id='r2'", True, "a release unlinked from its version")
check(db11, "UPDATE ReleaseTrains SET BetaNumber=1 WHERE Id='r2'", True, "a Beta release renumbered while outside a version")
check(db11, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r2'", False, "a release linked into a slot a live release holds", expect="UNIQUE")
check(db11, "UPDATE ReleaseTrains SET BetaNumber=3 WHERE Id='r2'", True, "a release given a free number")
check(db11, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r2'", True, "a release linked into a free slot")
check(db11, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseVersionId) VALUES('r10','j','2026-11-30',?,?,'v1')", False, "a release linked to a version at insert without a type", (NOW, NOW), expect="needs a release type")
# ---- Clients (REOS-118, RT3, D47): Standard or OnDemand; only an OnDemand client has a CERT environment, one of its own workspace's ----
db10 = db_fresh()
db10.executescript("""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z');
INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('eC','CERT','Staging','2026-10-20T14:00:00Z');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('eX','CERT','Staging','2026-10-20T14:00:00Z','w2');
""")
C = "INSERT INTO Clients(Id,Name,Segment,CertEnvironmentId,CreatedAt,WorkspaceId) VALUES(?,?,?,?,?,?)"
check(db10, C, True, "a Standard client with no CERT environment", ('c1', 'Acme', 'Standard', None, NOW, 'default'))
check(db10, C, True, "an OnDemand client with a CERT environment of its workspace", ('c2', 'Globex', 'OnDemand', 'eC', NOW, 'default'))
check(db10, C, False, "a Standard client with a CERT environment", ('c3', 'Initech', 'Standard', 'eC', NOW, 'default'), expect="Only an On-Demand client has a CERT environment")
check(db10, C, False, "an OnDemand client without a CERT environment", ('c4', 'Hooli', 'OnDemand', None, NOW, 'default'), expect="needs a CERT environment")
check(db10, C, False, "a segment that is neither Standard nor OnDemand", ('c5', 'Umbrella', 'Premium', None, NOW, 'default'), expect="CHECK")
check(db10, C, False, "an OnDemand client whose CERT environment is another workspace's", ('c6', 'Soylent', 'OnDemand', 'eX', NOW, 'default'), expect="belongs to another workspace")
check(db10, C, False, "a client whose name is taken in the workspace (any case)", ('c7', 'ACME', 'Standard', None, NOW, 'default'), expect="UNIQUE")
check(db10, C, True, "the same name in another workspace", ('c8', 'Acme', 'Standard', None, NOW, 'w2'))
check(db10, C, False, "a blank name", ('c9', '   ', 'Standard', None, NOW, 'default'), expect="CHECK")
check(db10, C, False, "a name over 200 characters", ('c10', 'x' * 201, 'Standard', None, NOW, 'default'), expect="CHECK")
check(db10, "UPDATE Clients SET Segment='Standard' WHERE Id='c2'", False, "an OnDemand client made Standard with its environment kept", expect="Only an On-Demand client has a CERT environment")
check(db10, "UPDATE Clients SET Segment='Standard', CertEnvironmentId=NULL WHERE Id='c2'", True, "an OnDemand client made Standard with the environment cleared")
check(db10, "UPDATE Clients SET Segment='OnDemand' WHERE Id='c2'", False, "a client made OnDemand without an environment", expect="needs a CERT environment")
check(db10, "UPDATE Clients SET Segment='OnDemand', CertEnvironmentId='eC' WHERE Id='c2'", True, "a client made OnDemand with an environment")
check(db10, "UPDATE Clients SET CertEnvironmentId=NULL WHERE Id='c2'", False, "an OnDemand client loses its environment", expect="needs a CERT environment")
check(db10, "UPDATE Clients SET CertEnvironmentId='eC' WHERE Id='c1'", False, "a Standard client given an environment", expect="Only an On-Demand client has a CERT environment")
check(db10, "UPDATE Clients SET CertEnvironmentId='eX' WHERE Id='c2'", False, "an OnDemand client moved to another workspace's environment", expect="belongs to another workspace")
check(db10, "UPDATE Clients SET WorkspaceId='w2' WHERE Id='c1'", False, "a client moved to another workspace", expect="cannot move to another workspace")
check(db10, "UPDATE Clients SET Name='Acme Corp', Version=2 WHERE Id='c1'", True, "a client renamed")
check(db10, "INSERT INTO ImportJobs(Id,Kind,FileName,Sha256,RowCount,Status,UploadedByUserId,CreatedAt) VALUES('ij1','Clients','c.csv','00',1,'Previewed','rte','2026-10-20T14:00:00Z')", True, "a Clients import job")

# ---- Client dates on a release (REOS-119, RT4, D47): an OnDemand client's offered and chosen date, one row per release and client ----
db11 = db_fresh()
db11.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('eC','CERT','Staging','{NOW}');
INSERT INTO Clients(Id,Name,Segment,CreatedAt) VALUES('cs','Acme','Standard','{NOW}');
INSERT INTO Clients(Id,Name,Segment,CertEnvironmentId,CreatedAt) VALUES('co','Globex','OnDemand','eC','{NOW}');
INSERT INTO Clients(Id,Name,Segment,CertEnvironmentId,CreatedAt) VALUES('co2','Initech','OnDemand','eC','{NOW}');
INSERT INTO Clients(Id,Name,Segment,CreatedAt,WorkspaceId) VALUES('cx','Hooli','Standard','{NOW}','w2');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('tp','Prod','2026-12-01','{NOW}','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tx','EU','2026-12-01','{NOW}','{NOW}','w2');
""")
D = "INSERT INTO ReleaseClientDates(Id,ReleaseTrainId,ClientId,OfferedDate,ChosenDate,ChosenByUserId,ChosenAt,CreatedAt,WorkspaceId) VALUES(?,?,?,?,?,?,?,?,?)"
check(db11, D, True, "an OnDemand client offered a date", ('d1', 'tp', 'co', '2026-12-08', None, None, None, NOW, 'default'))
check(db11, D, True, "an OnDemand client with a chosen date, who and when", ('d2', 'tp', 'co2', '2026-12-08', '2026-12-10', 'rte', NOW, NOW, 'default'))
check(db11, D, False, "a Standard client on the dates list", ('d3', 'tp', 'cs', '2026-12-08', None, None, None, NOW, 'default'), expect="Only an On-Demand client")
check(db11, D, False, "a second row for the same release and client", ('d4', 'tp', 'co', '2026-12-09', None, None, None, NOW, 'default'), expect="UNIQUE")
check(db11, D, False, "a chosen date nobody recorded", ('d5', 'tp', 'co2', '2026-12-08', '2026-12-10', None, None, NOW, 'default'), expect="CHECK")
check(db11, D, False, "a recorder without a chosen date", ('d6', 'tp', 'co2', '2026-12-08', None, 'rte', NOW, NOW, 'default'), expect="CHECK")
check(db11, D, False, "an offered date that is not a calendar date", ('d7', 'tp', 'co2', '2026-13-45', None, None, None, NOW, 'default'), expect="CHECK")
check(db11, D, False, "a chosen date written as a timestamp", ('d8', 'tp', 'co2', '2026-12-08', '2026-12-10T00:00:00Z', 'rte', NOW, NOW, 'default'), expect="CHECK")
check(db11, D, False, "a release of another workspace", ('d9', 'tx', 'co', '2026-12-08', None, None, None, NOW, 'default'), expect="belongs to another workspace")
check(db11, D, False, "a client of another workspace", ('d10', 'tp', 'cx', '2026-12-08', None, None, None, NOW, 'default'), expect="belongs to another workspace")
check(db11, "UPDATE ReleaseClientDates SET OfferedDate='2026-12-09', Version=2 WHERE Id='d1'", True, "an offered date moved")
check(db11, "UPDATE ReleaseClientDates SET ChosenDate='2026-12-11', ChosenByUserId='rte', ChosenAt=? WHERE Id='d1'", True, "a chosen date recorded", (NOW,))
check(db11, "UPDATE ReleaseClientDates SET ChosenDate=NULL, ChosenByUserId=NULL, ChosenAt=NULL WHERE Id='d1'", True, "a chosen date cleared")
check(db11, "UPDATE ReleaseClientDates SET ChosenDate=NULL WHERE Id='d2'", False, "a chosen date cleared without clearing who and when", expect="CHECK")
check(db11, "UPDATE ReleaseClientDates SET ClientId='co2' WHERE Id='d1'", False, "a date moved to another client", expect="keeps its release and client")
check(db11, "UPDATE ReleaseClientDates SET ReleaseTrainId='tx' WHERE Id='d1'", False, "a date moved to another release", expect="keeps its release and client")
check(db11, "UPDATE ReleaseClientDates SET WorkspaceId='w2' WHERE Id='d1'", False, "a date moved to another workspace", expect="cannot move to another workspace")
db11.execute("DELETE FROM ReleaseTrains WHERE Id='tp'")
assert_true(db11.execute("SELECT COUNT(*) FROM ReleaseClientDates").fetchone()[0] == 0, "deleting a release removes its client dates")

# ---- Template governance (REOS-122, RT7): tasks and milestones in templates, versions, the approver is not the author, locked Compliance gates ----
print("\nTemplate governance (tasks, milestones, versions, approver is not the author, locked Compliance gates)")
db12 = db_fresh()
db12.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tmx','euops','EU Ops','w2');
INSERT INTO TrainTemplates(Id,Name,CreatedByUserId,LastEditedByUserId) VALUES('v1','Monthly','rte','rte');
INSERT INTO TemplateGates(Id,TemplateId,GateName,GateClass,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES
  ('v1g1','v1','Code Freeze','Standard',1,5,'Gated'),('v1g2','v1','Compliance Sign-off','Compliance',2,2,'Executing');
INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('v1k1','v1','v1g2','SOX evidence uploaded',1);
""")
A = "UPDATE TrainTemplates SET Status='Approved', ApprovedByUserId=?, ApprovedAt=? WHERE Id=?"
check(db12, A, False, "the author approves their own template", ('rte', NOW, 'v1'), expect="author of a template cannot approve it")
db12.execute("UPDATE TrainTemplates SET LastEditedByUserId='rm' WHERE Id='v1'")
check(db12, A, False, "the person who last changed the content approves it", ('rm', NOW, 'v1'), expect="author of a template cannot approve it")
db12.execute("UPDATE TrainTemplates SET LastEditedByUserId='rte' WHERE Id='v1'")
check(db12, A, True, "a Release Manager other than the author approves it", ('rm', NOW, 'v1'))
check(db12, "INSERT INTO TrainTemplates(Id,Name,Status,ApprovedByUserId,ApprovedAt,CreatedByUserId) VALUES('vx','Other','Approved','rte',?, 'rte')", False, "a template inserted already approved by its author", (NOW,), expect="author of a template cannot approve it")
check(db12, "INSERT INTO TrainTemplates(Id,Name,Status,ApprovedByUserId,ApprovedAt) VALUES('vy','Seeded','Approved','rte',?)", True, "an approved template with no recorded author (made before RT7)", (NOW,))

# version 2 of Monthly: same name, VersionNo 2, supersedes v1
V2 = "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,CreatedByUserId,LastEditedByUserId) VALUES(?,?,?,?,'rm','rm')"
check(db12, V2, True, "a new version keeps the name with the next version number", ('v2', 'Monthly', 2, 'v1'))
check(db12, V2, False, "a second version 2 of the same name", ('v2b', 'Monthly', 2, 'v1'), expect="UNIQUE")
check(db12, V2, False, "version 0", ('v0', 'Monthly', 0, 'v1'), expect="CHECK")
check(db12, "UPDATE TrainTemplates SET SupersedesTemplateId='v2' WHERE Id='v2'", False, "a template that supersedes itself", expect="CHECK")
db12.execute("INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('wx','Monthly','w2')")
check(db12, "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,WorkspaceId) VALUES('wy','Monthly',2,'wx','w2')", True, "a version that supersedes one in its own workspace")
check(db12, "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,WorkspaceId) VALUES('wz','Other',2,'v1','w2')", False, "a version that supersedes a template of another workspace", expect="previous version belongs to another workspace")
check(db12, "UPDATE TrainTemplates SET SupersedesTemplateId='wx' WHERE Id='v2'", False, "a version moved to supersede another workspace's template", expect="previous version belongs to another workspace")
check(db12, "INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('wm','Monthly','w2')", False, "the same name and version twice in a workspace", expect="UNIQUE")

# v2 of Monthly has its own gates and tasks (a template's gates are replaced wholesale while it is a Draft)
db12.executescript("""
INSERT INTO TemplateGates(Id,TemplateId,GateName,GateClass,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES
  ('v2g1','v2','Code Freeze','Standard',1,4,'Gated'),('v2g2','v2','Compliance Sign-off','Compliance',2,2,'Executing');
INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('v2k1','v2','v2g2','SOX evidence uploaded',1);
""")

# template tasks and milestones
K = "INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,OwnerTeamId,SequenceOrder) VALUES(?,?,?,?,?,?)"
check(db12, K, True, "a template task on a gate of its template", ('k2', 'v1', 'v1g1', 'Tag repos', 'tm1', 1))
check(db12, K, False, "a second task at the same place on the gate", ('k3', 'v1', 'v1g1', 'Tag repos again', None, 1), expect="UNIQUE")
check(db12, K, False, "a task on a gate of another template", ('k4', 'v1', 'v2g1', 'Elsewhere', None, 5), expect="gate belongs to another template")
check(db12, K, False, "a task owned by another workspace's team", ('k5', 'v1', 'v1g1', 'Foreign', 'tmx', 6), expect="team belongs to another workspace")
check(db12, K, False, "a blank task description", ('k6', 'v1', 'v1g1', '   ', None, 7), expect="CHECK")
check(db12, K, False, "a task description over 500 characters", ('k7', 'v1', 'v1g1', 'x' * 501, None, 8), expect="CHECK")
check(db12, "UPDATE TemplateTasks SET TemplateGateId='v2g1' WHERE Id='k2'", False, "a task moved to a gate of another template", expect="gate belongs to another template")
db12.execute("INSERT INTO TrainTemplates(Id,Name) VALUES('del','To delete')")
db12.execute("INSERT INTO TemplateGates(Id,TemplateId,GateName,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES('delg','del','G',1,1,'Gated')")
db12.execute("INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('delk','del','delg','t',1)")
db12.execute("DELETE FROM TemplateGates WHERE Id='delg'")
assert_true(db12.execute("SELECT COUNT(*) FROM TemplateTasks WHERE Id='delk'").fetchone()[0] == 0, "deleting a template gate removes its tasks")

M = "INSERT INTO TemplateMilestones(Id,TemplateId,Name,OffsetDays,OwnerTeamId,SequenceOrder) VALUES(?,?,?,?,?,?)"
check(db12, M, True, "a template milestone 14 days before the target", ('m1', 'v1', 'Code complete', -14, 'tm1', 1))
check(db12, M, True, "a template milestone after the target", ('m2', 'v1', 'Hypercare exit', 7, None, 2))
check(db12, M, False, "a milestone at the same place twice", ('m3', 'v1', 'Again', -3, None, 1), expect="UNIQUE")
check(db12, M, False, "an offset over a year", ('m4', 'v1', 'Far', -366, None, 3), expect="CHECK")
check(db12, M, False, "a blank milestone name", ('m5', 'v1', ' ', -3, None, 4), expect="CHECK")
check(db12, M, False, "a milestone owned by another workspace's team", ('m6', 'v1', 'Foreign', -3, 'tmx', 5), expect="team belongs to another workspace")
check(db12, "UPDATE TemplateMilestones SET OwnerTeamId='tmx' WHERE Id='m1'", False, "a milestone given another workspace's team", expect="team belongs to another workspace")
db12.execute("DELETE FROM TrainTemplates WHERE Id='del'")
assert_true(db12.execute("SELECT COUNT(*) FROM TemplateTasks WHERE TemplateId='del'").fetchone()[0] == 0, "deleting a template removes its tasks and milestones")

# milestones on a release: an offset keeps the date tied to the target
TM = "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerTeamId,OffsetDays) VALUES(?,'t1',?,?,?,?)"
check(db12, TM, True, "a release milestone with an offset from the target", ('rm1', 'Code complete', '2026-10-16', 'tm1', -14))
check(db12, TM, True, "a release milestone with a fixed date (no offset)", ('rm2', 'UAT', '2026-10-21', None, None))
check(db12, TM, False, "a release milestone offset over a year", ('rm3', 'Far', '2026-10-21', None, 400), expect="CHECK")

# locked Compliance gates on a release
db12.execute("UPDATE ReleaseTrains SET TemplateId='v1' WHERE Id='t1'")
db12.execute(f"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','Plain','2026-11-30','{NOW}','{NOW}')")
G = "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,TemplateLocked) VALUES(?,?,?,?,?,2,'2026-10-28','Executing','gov1',?)"
check(db12, G, True, "a Compliance gate from the template, locked", ('lg1', 't1', 'Compliance from template', 'Compliance', 10, 1))
check(db12, G, False, "a locked Standard gate", ('lg2', 't1', 'Standard locked', 'Standard', 11, 1), expect="CHECK")
check(db12, G, False, "a locked gate on a release made without a template", ('lg3', 't2', 'No template', 'Compliance', 1, 1), expect="Only a gate of a release made from a template")
check(db12, G, True, "a Compliance gate a planner added, not locked", ('lg4', 't1', 'Added by a planner', 'Compliance', 12, 0))
check(db12, "UPDATE StageGates SET GateClass='Standard' WHERE Id='lg1'", False, "a locked Compliance gate downgraded", expect="cannot be downgraded or unlocked")
check(db12, "UPDATE StageGates SET TemplateLocked=0 WHERE Id='lg1'", False, "a locked gate unlocked", expect="cannot be downgraded or unlocked")
check(db12, "DELETE FROM StageGates WHERE Id='lg1'", False, "a locked Compliance gate removed", expect="cannot be removed")
check(db12, "UPDATE StageGates SET OwnerUserId='gov2', Version=2 WHERE Id='lg1'", True, "a locked gate given another owner")
check(db12, "UPDATE StageGates SET OffsetDays=3, DueOn='2026-10-27' WHERE Id='lg1'", True, "a locked gate moved to another day")
check(db12, "UPDATE StageGates SET GateClass='Standard' WHERE Id='lg4'", True, "an unlocked Compliance gate downgraded")
check(db12, "DELETE FROM StageGates WHERE Id='lg4'", True, "an unlocked gate removed")
db12.execute("DELETE FROM ReleaseTrains WHERE Id='t1'")
assert_true(db12.execute("SELECT COUNT(*) FROM StageGates WHERE ReleaseTrainId='t1'").fetchone()[0] == 0, "deleting a release removes its locked gates too")

print("\nAdd-on modules per workspace (D56, D57, D63, REOS-174)")
db13 = db_fresh()
db13.execute(f"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}')")
assert_true(db13.execute("SELECT COUNT(*) FROM WorkspaceModules").fetchone()[0] == 0, "a new database has no module enabled (off by default)")
WM = "INSERT INTO WorkspaceModules(WorkspaceId,ModuleKey,Enabled,EnabledByUserId,EnabledAt) VALUES(?,?,?,?,?)"
check(db13, WM, True, "enable a module with who and when", ('default', 'cab', 1, 'rte', NOW))
check(db13, WM, True, "the same module in another workspace", ('w2', 'cab', 1, 'rte', NOW))
check(db13, WM, True, "a row that says off needs neither", ('default', 'ai', 0, None, None))
check(db13, WM, False, "a module twice in one workspace", ('default', 'cab', 0, None, None), expect="UNIQUE")
check(db13, WM, False, "enabled without who", ('w2', 'ai', 1, None, NOW), expect="CHECK")
check(db13, WM, False, "enabled without when", ('w2', 'ai', 1, 'rte', None), expect="CHECK")
check(db13, WM, False, "enabled by a person who does not exist", ('w2', 'ai', 1, 'nobody', NOW), expect="FOREIGN KEY")
check(db13, WM, False, "a module of a workspace that does not exist", ('nowhere', 'ai', 0, None, None), expect="FOREIGN KEY")
check(db13, WM, False, "a key with capitals", ('w2', 'CAB', 0, None, None), expect="CHECK")
check(db13, WM, False, "a key with a space", ('w2', 'a b', 0, None, None), expect="CHECK")
check(db13, WM, False, "an empty key", ('w2', '', 0, None, None), expect="CHECK")
check(db13, WM, False, "Enabled outside 0 and 1", ('w2', 'ai', 2, 'rte', NOW), expect="CHECK")
check(db13, "INSERT INTO WorkspaceModules(WorkspaceId,ModuleKey,PlanSource) VALUES('w2','ai','Gift')", False, "a plan source outside Default and Plan", expect="CHECK")
check(db13, "INSERT INTO WorkspaceModules(WorkspaceId,ModuleKey) VALUES('w2','ai')", True, "defaults: off, Default plan source, version 1")
assert_true(db13.execute("SELECT Enabled, PlanSource, Version FROM WorkspaceModules WHERE WorkspaceId='w2' AND ModuleKey='ai'").fetchone() == (0, 'Default', 1), "the defaults are off, Default, version 1")
check(db13, "UPDATE WorkspaceModules SET Enabled=0 WHERE WorkspaceId='default' AND ModuleKey='cab'", True, "disable keeps the row (the module's data is kept)")
db13.execute("DELETE FROM Workspaces WHERE Id='w2'")
assert_true(db13.execute("SELECT COUNT(*) FROM WorkspaceModules WHERE WorkspaceId='w2'").fetchone()[0] == 0, "deleting a workspace removes its module rows")

print("Outbound webhooks (REOS-164, D61): subscriptions, the outbox/delivery log, attempts")
db15 = db_fresh()
db15.execute("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu',?)", (NOW,))
H15 = lambda c: c * 64
WS = "INSERT INTO WebhookSubscriptions(Id,Name,ProtectedUrl,UrlHmac,Host,EventTypes,CreatedByUserId,CreatedAt{x}) VALUES('{i}','CI','CfDJ8x','{h}','hooks.example.com','{ev}','rte',?{v})"
check(db15, WS.format(i='ws1', h=H15('a'), ev='release.created,gate.failed', x='', v=''), True, "a subscription to two events", (NOW,))
check(db15, WS.format(i='ws2', h=H15('a'), ev='*', x='', v=''), False, "the same address twice in one workspace", (NOW,), expect="UNIQUE")
check(db15, WS.format(i='ws2', h=H15('a'), ev='*', x=',WorkspaceId', v=",'w2'"), True, "the same address in another workspace, for every event", (NOW,))
check(db15, WS.format(i='ws3', h='nothex', ev='*', x='', v=''), False, "an address hash that is not 64 hex characters", (NOW,), expect="CHECK")
check(db15, WS.format(i='ws3', h=H15('b'), ev='Release.Created', x='', v=''), False, "an event name with capitals", (NOW,), expect="CHECK")
check(db15, WS.format(i='ws3', h=H15('b'), ev='release.created,', x='', v=''), False, "an event list with a trailing comma", (NOW,), expect="CHECK")
check(db15, WS.format(i='ws3', h=H15('b'), ev='', x='', v=''), False, "an empty event list", (NOW,), expect="CHECK")
check(db15, "UPDATE WebhookSubscriptions SET Status='Gone' WHERE Id='ws1'", False, "a subscription status outside Active and Paused", expect="CHECK")
check(db15, "UPDATE WebhookSubscriptions SET Status='Paused' WHERE Id='ws1'", True, "a subscription can be paused")
check(db15, "UPDATE WebhookSubscriptions SET WorkspaceId='w2' WHERE Id='ws1'", False, "a subscription moved to another workspace", expect="cannot move to another workspace")
check(db15, "INSERT INTO WebhookSubscriptions(Id,Name,ProtectedUrl,UrlHmac,Host,EventTypes,CreatedByUserId,CreatedAt,SecretVersion) VALUES('ws4','x','CfDJ8x',?,'h.example.com','*','rte',?,0)", False, "a secret version below 1", (H15('c'), NOW), expect="CHECK")
WD = "INSERT INTO WebhookDeliveries(Id,SubscriptionId,EventId,EventType,PayloadJson,Status,NextAttemptAt,DeliveredAt,FinishedAt,CreatedAt{x}) VALUES('{i}','{s}','ev1','release.created','{{}}','{st}',{na},{da},{fa},?{v})"
def wd(i, s='ws1', st='Pending', na="'2026-10-21T14:00:00Z'", da='NULL', fa='NULL', x='', v=''): return WD.format(i=i, s=s, st=st, na=na, da=da, fa=fa, x=x, v=v)
check(db15, wd('d1'), True, "a pending delivery with its next attempt time", (NOW,))
check(db15, wd('d2', na='NULL'), False, "a pending delivery without a next attempt time", (NOW,), expect="CHECK")
check(db15, wd('d2', st='Delivered', na='NULL', da="'2026-10-21T14:00:00Z'", fa="'2026-10-21T14:00:00Z'"), True, "a delivered delivery with its time", (NOW,))
check(db15, wd('d3', st='Delivered', na='NULL', fa="'2026-10-21T14:00:00Z'"), False, "a delivered delivery without DeliveredAt", (NOW,), expect="CHECK")
check(db15, wd('d3', st='DeadLetter', na="'2026-10-21T14:00:00Z'", fa="'2026-10-21T14:00:00Z'"), False, "a dead letter that still has a next attempt", (NOW,), expect="CHECK")
check(db15, wd('d3', st='DeadLetter', na='NULL', fa="'2026-10-21T14:00:00Z'"), True, "a dead letter with its finish time", (NOW,))
check(db15, wd('d4', st='Lost', na='NULL', fa="'2026-10-21T14:00:00Z'"), False, "a delivery status outside the three", (NOW,), expect="CHECK")
check(db15, wd('d4', s='ws2', x=',WorkspaceId', v=",'default'"), False, "a delivery for another workspace's subscription", (NOW,), expect="belongs to another workspace")
check(db15, "UPDATE WebhookDeliveries SET Status='Pending', NextAttemptAt='2026-10-21T15:00:00Z', FinishedAt=NULL WHERE Id='d3'", False, "a dead letter put back to pending", expect="replay it")
check(db15, "UPDATE WebhookDeliveries SET Status='Pending', NextAttemptAt='2026-10-21T15:00:00Z', FinishedAt=NULL, DeliveredAt=NULL WHERE Id='d2'", False, "a delivered delivery put back to pending", expect="replay it")
check(db15, "UPDATE WebhookDeliveries SET LastStatusCode=99 WHERE Id='d1'", False, "a status code that is not an HTTP status", expect="CHECK")
check(db15, "UPDATE WebhookDeliveries SET Status='Delivered', NextAttemptAt=NULL, DeliveredAt='2026-10-21T14:05:00Z', FinishedAt='2026-10-21T14:05:00Z' WHERE Id='d1'", True, "a pending delivery becomes delivered")
check(db15, "UPDATE WebhookDeliveries SET SubscriptionId='ws2' WHERE Id='d1'", False, "a delivery moved to another subscription", expect="cannot move to another workspace")
check(db15, "INSERT INTO WebhookDeliveries(Id,SubscriptionId,EventId,EventType,PayloadJson,Status,NextAttemptAt,CreatedAt,ReplayOfDeliveryId) VALUES('d5','ws1','ev1','release.created','{}','Pending','2026-10-21T14:00:00Z',?,'d3')", True, "a replay is a new delivery that points at the one it repeats", (NOW,))
check(db15, "INSERT INTO WebhookDeliveries(Id,SubscriptionId,EventId,EventType,PayloadJson,Status,NextAttemptAt,CreatedAt) VALUES('d6','ws1','ev1','Release.Created','{}','Pending','2026-10-21T14:00:00Z',?)", False, "an event type with capitals", (NOW,), expect="CHECK")
check(db15, "INSERT INTO WebhookDeliveries(Id,SubscriptionId,EventId,EventType,PayloadJson,Status,NextAttemptAt,CreatedAt) VALUES('d6','ws1','ev1','release.created','','Pending','2026-10-21T14:00:00Z',?)", False, "an empty payload", (NOW,), expect="CHECK")
WA = "INSERT INTO WebhookDeliveryAttempts(Id,DeliveryId,AttemptNo,AttemptedAt,StatusCode,DurationMs,Error{x}) VALUES('{i}','{d}',{n},?,{sc},12,NULL{v})"
check(db15, WA.format(i='a1', d='d1', n=1, sc=500, x='', v=''), True, "an attempt that got a 500", (NOW,))
check(db15, WA.format(i='a2', d='d1', n=1, sc='NULL', x='', v=''), False, "attempt 1 twice for one delivery", (NOW,), expect="UNIQUE")
check(db15, WA.format(i='a2', d='d1', n=0, sc='NULL', x='', v=''), False, "attempt number 0", (NOW,), expect="CHECK")
check(db15, WA.format(i='a2', d='d1', n=2, sc='NULL', x='', v=''), True, "an attempt that got no answer (no status code)", (NOW,))
check(db15, WA.format(i='a3', d='d1', n=3, sc=200, x=',WorkspaceId', v=",'w2'"), False, "an attempt filed under another workspace than its delivery", (NOW,), expect="belongs to another workspace")
check(db15, "UPDATE WebhookDeliveryAttempts SET WorkspaceId='w2' WHERE Id='a1'", False, "an attempt moved to another workspace", expect="cannot move to another workspace")
check(db15, "DELETE FROM WebhookSubscriptions WHERE Id='ws1'", True, "deleting a subscription removes its deliveries and their attempts")
assert_true(db15.execute("SELECT (SELECT COUNT(*) FROM WebhookDeliveries WHERE SubscriptionId='ws1'), (SELECT COUNT(*) FROM WebhookDeliveryAttempts)").fetchone() == (0, 0), "no delivery or attempt outlives its subscription")
check(db15, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al1','Webhook','DeliveryFailed','fp1','3 deliveries dead-lettered',?,?)", True, "a webhook delivery failure can be raised as a sync alert", (NOW, NOW))

print("\nCAB module: change requests, meetings, decisions and separation of duties (D56, D63, REOS-175, REOS-177)")
db14 = db_fresh()
db14.executescript(f"""
INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('chair','chair@x.com','Chair','ReleaseManager'),('out','out@x.com','Outsider','Viewer');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('default','chair','ReleaseManager','{NOW}');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','out','Viewer','{NOW}'),('w2','rte','RTE','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{NOW}','{NOW}','w2');
INSERT INTO GoNoGoDecisions(Id,ReleaseTrainId,Decision,DecidedByUserId,DecidedAt,GateSnapshotJson) VALUES('gn1','t1','Go','rte','{NOW}','[]'),('gn2','t2','Go','rte','{NOW}','[]');
""")
CR = ("INSERT INTO ChangeRequests(Id,WorkspaceId,ChangeKey,Title,ChangeType,Status,RiskLevel,RequestedByUserId,CreatedByUserId,ReleaseTrainId,GoNoGoDecisionId,PlannedStartAt,PlannedEndAt,CreatedAt) "
      "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def cr(i, key=None, ws='default', typ='Normal', status='Draft', risk='Medium', req='dev', by=None, train=None, gn=None, start=None, end=None):
    return (i, ws, key or 'CHG-' + i, 'Change ' + i, typ, status, risk, req, by or req, train, gn, start, end, NOW)
check(db14, CR, True, "a change request with the defaults", cr('c0'))
assert_true(db14.execute("SELECT Status, RiskLevel, Version FROM ChangeRequests WHERE Id='c0'").fetchone() == ('Draft', 'Medium', 1), "a new change is a Draft of Medium risk, version 1")
check(db14, CR, True, "a change linked to a release and its Go/No-Go decision, with a window", cr('c1', train='t1', gn='gn1', start='2026-10-30T02:00:00Z', end='2026-10-30T04:00:00Z'))
check(db14, CR, False, "the same change key twice in a workspace", cr('cx', key='CHG-c0'), expect="UNIQUE")
check(db14, CR, True, "the same change key in another workspace", cr('cy', key='CHG-c0', ws='w2', req='out'))
check(db14, CR, False, "a type outside Standard, Normal, Emergency", cr('cz', typ='Major'), expect="CHECK")
check(db14, CR, False, "a status outside the seven", cr('cz', status='Scheduled'), expect="CHECK")
check(db14, CR, False, "a risk level outside the four", cr('cz', risk='Extreme'), expect="CHECK")
check(db14, CR, False, "a window with a start and no end", cr('cz', start='2026-10-30T02:00:00Z'), expect="CHECK")
check(db14, CR, False, "a window that ends before it starts", cr('cz', start='2026-10-30T04:00:00Z', end='2026-10-30T02:00:00Z'), expect="CHECK")
check(db14, "INSERT INTO ChangeRequests(Id,ChangeKey,Title,ChangeType,RequestedByUserId,CreatedByUserId,CreatedAt) VALUES('cz','K','   ','Normal','dev','dev','" + NOW + "')", False, "a blank title", expect="CHECK")
check(db14, CR, False, "a change with a release of another workspace", cr('cz', train='t2'), expect="release belongs to another workspace")
check(db14, CR, False, "a change with a Go/No-Go decision of another workspace", cr('cz', gn='gn2'), expect="Go/No-Go decision belongs to another workspace")
check(db14, CR, False, "a Go/No-Go decision of a different release than the linked one", cr('cz', train='t2', gn='gn1', ws='w2', req='out'), expect="belongs to another")
check(db14, CR, False, "a requester who is not a member of the workspace", cr('cz', req='out'), expect="requester is not a member")
check(db14, CR, False, "a creator who is not a member of the workspace", cr('cz', by='out'), expect="created the change is not a member")
check(db14, "UPDATE ChangeRequests SET WorkspaceId='w2' WHERE Id='c0'", False, "a change moved to another workspace", expect="cannot move to another workspace")
check(db14, "UPDATE ChangeRequests SET ReleaseTrainId='t2' WHERE Id='c0'", False, "a change re-linked to a release of another workspace", expect="release belongs to another workspace")
check(db14, "DELETE FROM ChangeRequests WHERE Id='c0'", False, "a change request deleted", expect="kept for the record")

# Status moves
def mv(i, to, who='rte'):
    return f"UPDATE ChangeRequests SET Status='{to}', LastChangedByUserId='{who}' WHERE Id='{i}'"
check(db14, mv('c0', 'Approved'), False, "Draft straight to Approved", expect="Illegal change request status move")
check(db14, mv('c0', 'Implemented'), False, "Draft straight to Implemented", expect="Illegal change request status move")
check(db14, mv('c0', 'Closed'), False, "Draft straight to Closed", expect="Illegal change request status move")
check(db14, mv('c0', 'Submitted'), True, "Draft to Submitted")
check(db14, mv('c0', 'Draft'), False, "Submitted back to Draft", expect="Illegal change request status move")
check(db14, mv('c0', 'Implemented'), False, "a Normal change implemented before it is approved", expect="Only an Emergency change")
check(db14, "UPDATE ChangeRequests SET Status='Approved', DecidedByUserId='gov1', DecidedAt='" + NOW + "', LastChangedByUserId='gov1' WHERE Id='c0'", False, "approved with no recorded decision", expect="recorded CAB decision")
check(db14, mv('c0', 'Cancelled'), True, "Submitted to Cancelled")
check(db14, mv('c0', 'Submitted'), False, "Cancelled is final", expect="Illegal change request status move")

# Meetings, agenda, attendees
M = "INSERT INTO CabMeetings(Id,WorkspaceId,Title,StartsAt,EndsAt,ChairUserId,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,?)"
check(db14, M, True, "a CAB meeting with a chair and a window", ('m1', 'default', 'Weekly CAB', '2026-10-27T15:00:00Z', '2026-10-27T16:00:00Z', 'chair', 'rm', NOW))
check(db14, M, False, "a meeting that ends before it starts", ('m9', 'default', 'x', '2026-10-27T16:00:00Z', '2026-10-27T15:00:00Z', 'chair', 'rm', NOW), expect="CHECK")
check(db14, M, False, "a chair who is not a member of the workspace", ('m9', 'w2', 'x', '2026-10-27T15:00:00Z', '2026-10-27T16:00:00Z', 'chair', 'rm', NOW), expect="chair is not a member")
check(db14, "UPDATE CabMeetings SET WorkspaceId='w2' WHERE Id='m1'", False, "a meeting moved to another workspace", expect="cannot move to another workspace")
check(db14, "UPDATE CabMeetings SET ChairUserId='out' WHERE Id='m1'", False, "a meeting given a chair from outside the workspace", expect="chair is not a member")
check(db14, "UPDATE CabMeetings SET Status='Completed' WHERE Id='m1'", False, "a meeting completed without being held", expect="Illegal CAB meeting status move")
check(db14, "UPDATE CabMeetings SET Status='InProgress' WHERE Id='m1'", True, "a meeting started")
check(db14, "UPDATE CabMeetings SET Status='Planned' WHERE Id='m1'", False, "a meeting that cannot go back to Planned", expect="Illegal CAB meeting status move")
check(db14, "UPDATE CabMeetings SET Status='Completed' WHERE Id='m1'", True, "a meeting completed")
check(db14, "UPDATE CabMeetings SET Status='Cancelled' WHERE Id='m1'", False, "a completed meeting cancelled", expect="Illegal CAB meeting status move")
db14.execute(M, ('m2', 'default', 'Next CAB', '2026-11-03T15:00:00Z', '2026-11-03T16:00:00Z', 'chair', 'rm', NOW))
db14.execute(M, ('mw', 'w2', 'EU CAB', '2026-11-03T15:00:00Z', '2026-11-03T16:00:00Z', 'out', 'out', NOW))
A = "INSERT INTO CabAgendaItems(Id,MeetingId,ChangeRequestId,SequenceOrder) VALUES(?,?,?,?)"
check(db14, A, True, "a change on a meeting's agenda", ('a1', 'm2', 'c1', 1))
check(db14, A, False, "the same change twice on one agenda", ('a2', 'm2', 'c1', 2), expect="UNIQUE")
check(db14, A, False, "an agenda position below 1", ('a2', 'm2', 'c0', 0), expect="CHECK")
check(db14, A, False, "a change on the agenda of another workspace's meeting", ('a3', 'mw', 'c1', 1), expect="another workspace than the meeting")
check(db14, "UPDATE CabAgendaItems SET MeetingId='m1' WHERE Id='a1'", False, "an agenda item moved to another meeting", expect="keeps its meeting and its change")
check(db14, "UPDATE CabAgendaItems SET Notes='Discuss rollback', SequenceOrder=2, Version=2 WHERE Id='a1'", True, "agenda notes and order edited")
T = "INSERT INTO CabAttendees(MeetingId,UserId,AttendeeRole,Attendance) VALUES(?,?,?,?)"
check(db14, T, True, "the chair invited", ('m2', 'chair', 'Member', 'Invited'))
check(db14, T, False, "the same person twice at one meeting", ('m2', 'chair', 'Guest', 'Invited'), expect="UNIQUE")
check(db14, T, False, "an attendee from outside the workspace", ('m2', 'out', 'Guest', 'Invited'), expect="attendee is not a member")
check(db14, T, False, "an attendee role outside Member and Guest", ('m2', 'gov1', 'Chair', 'Invited'), expect="CHECK")
check(db14, T, False, "an attendance outside the three", ('m2', 'gov1', 'Member', 'Maybe'), expect="CHECK")
check(db14, "UPDATE CabAttendees SET Attendance='Attended', Version=2 WHERE MeetingId='m2' AND UserId='chair'", True, "attendance recorded")
check(db14, "UPDATE CabAttendees SET UserId='gov1' WHERE MeetingId='m2' AND UserId='chair'", False, "an attendee row given to someone else", expect="keeps its meeting and its person")

# Decisions and separation of duties (REOS-177)
D = "INSERT INTO CabDecisions(Id,ChangeRequestId,MeetingId,Decision,Retroactive,DecidedByUserId,DecidedAt) VALUES(?,?,?,?,?,?,?)"
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='c1'")
def approve(i, by, status='Approved'):
    return f"UPDATE ChangeRequests SET Status='{status}', DecidedByUserId='{by}', DecidedAt='{NOW}', LastChangedByUserId='{by}' WHERE Id='{i}'"
check(db14, D, False, "the requester approves their own change", ('d1', 'c1', None, 'Approved', 0, 'dev', NOW), expect="you cannot approve or reject a change you requested")
check(db14, D, False, "the requester rejects their own change", ('d1', 'c1', None, 'Rejected', 0, 'dev', NOW), expect="you cannot approve or reject a change you requested")
check(db14, D, True, "the requester defers their own change (not a verdict)", ('d0', 'c1', None, 'Deferred', 0, 'dev', NOW))
check(db14, D, False, "a decision by someone outside the workspace", ('d1', 'c1', None, 'Approved', 0, 'out', NOW), expect="decider is not a member")
check(db14, D, False, "a decision under another workspace's meeting", ('d1', 'c1', 'mw', 'Approved', 0, 'gov1', NOW), expect="meeting belongs to another workspace")
check(db14, D, False, "a decision outside the three", ('d1', 'c1', None, 'Maybe', 0, 'gov1', NOW), expect="CHECK")
check(db14, D, False, "a retroactive review of a change that is not Emergency", ('d1', 'c1', None, 'Approved', 1, 'gov1', NOW), expect="retroactive review is only for an Emergency")
check(db14, approve('c1', 'dev'), False, "the requester moves their own change to Approved (direct write)", expect="you cannot approve or reject a change you requested")
check(db14, f"UPDATE ChangeRequests SET Status='Approved', DecidedByUserId='gov1', DecidedAt='{NOW}', LastChangedByUserId='dev' WHERE Id='c1'", False, "the requester as last editor of the move to Approved", expect="you cannot approve or reject a change you requested")
check(db14, approve('c1', 'dev', 'Rejected'), False, "the requester moves their own change to Rejected", expect="you cannot approve or reject a change you requested")
check(db14, approve('c1', 'gov1'), False, "Approved by a decider with no decision on record", expect="recorded CAB decision")
check(db14, D, True, "a second person approves the change", ('d2', 'c1', None, 'Approved', 0, 'gov1', NOW))
check(db14, approve('c1', 'gov1', 'Rejected'), False, "Rejected when the decision on record is an approval", expect="recorded CAB decision")
check(db14, approve('c1', 'gov1') + "", True, "the change moves to Approved after a second person's recorded approval")
check(db14, D, False, "a decision on a change that is no longer waiting", ('d3', 'c1', None, 'Approved', 0, 'rm', NOW), expect="waiting for the CAB")
check(db14, "UPDATE CabDecisions SET Decision='Rejected' WHERE Id='d2'", False, "a decision edited", expect="CAB decisions are immutable")
check(db14, "DELETE FROM CabDecisions WHERE Id='d2'", False, "a decision deleted", expect="CAB decisions are immutable")
check(db14, mv('c1', 'Implemented'), True, "an approved change implemented")
check(db14, mv('c1', 'Closed'), True, "an implemented Normal change closed")

# Rule 2: the chair who raised the change is not its only approver. The chair keys in a change for dev (CreatedBy = chair, requester = dev).
db14.execute(CR, cr('c2', req='dev', by='chair'))
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='c2'")
db14.execute(A, ('a4', 'm2', 'c2', 3))
check(db14, D, True, "the chair records an approval of a change they keyed in for someone else", ('d4', 'c2', 'm2', 'Approved', 0, 'chair', NOW))
check(db14, approve('c2', 'chair'), False, "the chair as the only approver of a change they raised", expect="CAB chair cannot be the only approver")
check(db14, D, True, "a second approver is recorded", ('d5', 'c2', None, 'Approved', 0, 'gov1', NOW))
check(db14, approve('c2', 'chair'), True, "the chair's approval counts once a second approver is on record")
db14.execute(CR, cr('c3', req='dev', by='chair'))
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='c3'")
db14.execute(A, ('a5', 'm2', 'c3', 4))
db14.execute(D, ('d6', 'c3', None, 'Approved', 0, 'chair', NOW))
check(db14, approve('c3', 'chair'), False, "the chair recording outside the meeting is still the chair (the change is on their agenda)", expect="CAB chair cannot be the only approver")
db14.execute(CR, cr('c4', req='dev'))
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='c4'")
db14.execute(A, ('a6', 'm2', 'c4', 5))
db14.execute(D, ('d7', 'c4', 'm2', 'Approved', 0, 'chair', NOW))
check(db14, approve('c4', 'chair'), True, "a chair who did not raise the change may be its only approver")
db14.execute(CR, cr('c5', req='dev', by='chair'))
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='c5'")
db14.execute(A, ('a7', 'm2', 'c5', 6))
db14.execute(D, ('d8', 'c5', 'm2', 'Rejected', 0, 'chair', NOW))
check(db14, approve('c5', 'chair', 'Rejected'), True, "a rejection by the chair alone is allowed (the rule guards approvals)")
check(db14, mv('c5', 'Draft'), False, "Rejected is final", expect="Illegal change request status move")

# Rule 3: Emergency changes still need a second person; the review may come after the change is implemented
db14.execute(CR, cr('e1', typ='Emergency', req='dev'))
check(db14, mv('e1', 'Implemented'), False, "an Emergency change implemented straight from Draft", expect="Illegal change request status move")
db14.execute("UPDATE ChangeRequests SET Status='Submitted' WHERE Id='e1'")
check(db14, D, False, "a retroactive review before the change is implemented", ('r0', 'e1', None, 'Approved', 1, 'gov1', NOW), expect="retroactive review is only for an Emergency change that has been implemented")
check(db14, mv('e1', 'Implemented'), True, "an Emergency change implemented before approval")
check(db14, mv('e1', 'Closed'), False, "an Emergency change closed with no review", expect="needs a review by a second person")
check(db14, D, False, "the requester reviews their own Emergency change", ('r1', 'e1', None, 'Approved', 1, 'dev', NOW), expect="you cannot approve or reject a change you requested")
check(db14, mv('e1', 'Closed', 'dev'), False, "closed by the requester with no review", expect="needs a review by a second person")
check(db14, D, False, "a normal decision on an implemented change", ('r2', 'e1', None, 'Approved', 0, 'gov1', NOW), expect="waiting for the CAB")
check(db14, D, True, "a second person records the retroactive review", ('r3', 'e1', None, 'Approved', 1, 'gov1', NOW))
check(db14, mv('e1', 'Closed'), True, "the Emergency change closes after the second person's review")
db14.execute(CR, cr('e2', typ='Emergency', req='dev', status='Submitted'))
db14.execute("UPDATE ChangeRequests SET Status='Implemented' WHERE Id='e2'")
db14.execute(D, ('r4', 'e2', None, 'Rejected', 1, 'gov2', NOW))
check(db14, mv('e2', 'Closed'), True, "a retroactive rejection is recorded and the change can then be closed (the record shows it)")
db14.execute(CR, cr('e3', typ='Emergency', req='dev', status='Submitted'))
db14.execute("UPDATE ChangeRequests SET Status='Implemented' WHERE Id='e3'")
check(db14, D, False, "a deferred retroactive review (a review is a verdict)", ('r5', 'e3', None, 'Deferred', 1, 'gov1', NOW), expect="CHECK")
assert_true(db14.execute("SELECT Decision, Retroactive FROM CabDecisions WHERE ChangeRequestId='e2'").fetchone() == ('Rejected', 1), "the retroactive review is on record")

# ---- AI audit trail and inventory (REOS-184, D58): one immutable record per AI-assisted action, the human decision added once ----
print("\nAI actions: the audit trail of every AI-assisted action, and the persisted workspace controls (D58, REOS-184)")
db17 = db_fresh()
db17.executescript(f"""
INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('out','out@x.com','Outsider','Viewer');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','out','Viewer','{NOW}');
""")
H17 = lambda c: c * 64
AIA = ("INSERT INTO AiActions(Id,WorkspaceId,Feature,Provider,Model,PromptTemplateVersion,PromptHash,InputRefsJson,InputHash,Outcome,Detail,OutputText,OutputHash,RequestedByUserId,RequestedAt,Decision,FinalText,FinalHash,DecidedByUserId,DecidedAt) "
       "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def ai(i, ws='default', feature='release-notes-draft', outcome='Completed', out='Draft text', ohash=None, req='rte', decision='Pending', final=None, fhash=None, by=None, at=None, inh=None, detail=None, model='small-model'):
    if outcome == 'Completed' and ohash is None: ohash = H17('a')
    return (i, ws, feature, 'fake', model, 'release-notes/1', H17('b'), '[{"label":"Gate evidence","class":"ReleaseData","sha256":"' + H17('c') + '","chars":120}]',
            inh if inh is not None else (H17('d') if outcome in ('Completed', 'TimedOut', 'ProviderError') else None), outcome, detail, out if outcome == 'Completed' else None,
            ohash if outcome == 'Completed' else None, req, NOW, decision, final, fhash, by, at)
check(db17, AIA, True, "a completed AI action waiting for a human decision", ai('a1'))
assert_true(db17.execute("SELECT Decision, Version, Batch, Redactions FROM AiActions WHERE Id='a1'").fetchone() == ('Pending', 1, 0, 0), "a new action is Pending, version 1")
check(db17, AIA, True, "a refused call is recorded with no output and nothing to decide", ai('a2', outcome='ModuleOff', decision='NotApplicable', detail='The AI module is off in this workspace'))
check(db17, AIA, True, "a system (scheduled) request has no person", ai('a3', req=None))
check(db17, AIA, False, "a feature name with capitals", ai('ax', feature='Risk Score'), expect="CHECK")
check(db17, AIA, False, "an outcome outside the ten", ai('ax', outcome='Maybe'), expect="CHECK")
check(db17, AIA, False, "a completed call with no output", ai('ax', out=None) if False else ai('ax', out='x', ohash=None)[:11] + (None, None) + ai('ax')[13:], expect="CHECK")
check(db17, AIA, False, "a refused call that carries an output", ai('ax', outcome='Blocked', decision='NotApplicable')[:11] + ('leaked draft', H17('a')) + ai('ax')[13:], expect="CHECK")
check(db17, AIA, False, "a refused call that is waiting for a decision", ai('ax', outcome='NoKey', decision='Pending'), expect="CHECK")
check(db17, AIA, False, "a completed call marked not applicable", ai('ax', decision='NotApplicable'), expect="CHECK")
check(db17, AIA, False, "a model call with no input hash", ai('ax', inh='', outcome='Completed')[:8] + (None,) + ai('ax')[9:], expect="CHECK")
check(db17, AIA, False, "an output hash that is not 64 hex characters", ai('ax', ohash='xyz'), expect="CHECK")
check(db17, AIA, False, "an action by a person who is not in the workspace", ai('ax', req='out'), expect="person who asked is not a member")
check(db17, AIA, True, "the same person in the workspace they belong to", ai('a4', ws='w2', req='out'))
# the human decision, added once
check(db17, "UPDATE AiActions SET Decision='Accepted', DecidedByUserId='rm', DecidedAt=? WHERE Id='a1'", True, "the draft is accepted as it stands", (NOW,))
check(db17, "UPDATE AiActions SET Decision='Rejected', DecidedByUserId='rm', DecidedAt=? WHERE Id='a1'", False, "an accepted action changed to rejected", (NOW,), expect="decision on an AI action is final")
check(db17, "UPDATE AiActions SET DecisionNote='later' WHERE Id='a1'", False, "a note added after the decision", expect="decision on an AI action is final")
db17.execute(AIA, ai('a5'))
check(db17, "UPDATE AiActions SET Decision='Edited', DecidedByUserId='rm', DecidedAt=? WHERE Id='a5'", False, "an edit with no edited text", (NOW,), expect="CHECK")
check(db17, "UPDATE AiActions SET Decision='Edited', FinalText='Draft text', FinalHash=?, DecidedByUserId='rm', DecidedAt=? WHERE Id='a5'", False, "an edit that is the draft unchanged", (H17('a'), NOW), expect="CHECK")
check(db17, "UPDATE AiActions SET Decision='Edited', FinalText='Edited text', FinalHash=?, DecidedByUserId='rm', DecidedAt=? WHERE Id='a5'", True, "the draft is edited by a human: both are on record", (H17('e'), NOW))
assert_true(db17.execute("SELECT OutputText, FinalText FROM AiActions WHERE Id='a5'").fetchone() == ('Draft text', 'Edited text'), "the draft and the human edit are both kept")
db17.execute(AIA, ai('a6'))
check(db17, "UPDATE AiActions SET Decision='Accepted', DecidedByUserId='rm' WHERE Id='a6'", False, "a decision with no time", expect="CHECK")
check(db17, "UPDATE AiActions SET Decision='Accepted', DecidedAt=? WHERE Id='a6'", False, "a decision with no decider", (NOW,), expect="CHECK")
check(db17, "UPDATE AiActions SET Decision='Accepted', FinalText='x', FinalHash=?, DecidedByUserId='rm', DecidedAt=? WHERE Id='a6'", False, "an accepted action that carries edited text", (H17('e'), NOW), expect="CHECK")
check(db17, "UPDATE AiActions SET Decision='Accepted', DecidedByUserId='out', DecidedAt=? WHERE Id='a6'", False, "a decider from another workspace", (NOW,), expect="person who decided is not a member")
check(db17, "UPDATE AiActions SET Decision='Rejected', DecisionNote='Wrong release', DecidedByUserId='rm', DecidedAt=? WHERE Id='a6'", True, "the draft is rejected with a note", (NOW,))
# the record itself never changes
db17.execute(AIA, ai('a7'))
check(db17, "UPDATE AiActions SET OutputText='Better draft' WHERE Id='a7'", False, "the model's output rewritten while pending", expect="record does not change")
check(db17, "UPDATE AiActions SET Model='other-model' WHERE Id='a7'", False, "the model rewritten", expect="record does not change")
check(db17, "UPDATE AiActions SET InputHash=? WHERE Id='a7'", False, "the input hash rewritten", (H17('f'),), expect="record does not change")
check(db17, "UPDATE AiActions SET RequestedByUserId='rm' WHERE Id='a7'", False, "the requester rewritten", expect="record does not change")
check(db17, "UPDATE AiActions SET WorkspaceId='w2' WHERE Id='a7'", False, "an action moved to another workspace", expect="cannot move to another workspace")
check(db17, "UPDATE AiActions SET Detail='x' WHERE Id='a2'", False, "a refused action changed", expect="decision on an AI action is final")
check(db17, "DELETE FROM AiActions WHERE Id='a7'", False, "an AI action deleted", expect="kept for the record")
check(db17, "DELETE FROM AiActions WHERE Id='a1'", False, "a decided AI action deleted", expect="kept for the record")
check(db17, "INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action,AfterJson) VALUES(?,'AiAction','a7','Generated','{}')", True, "the audit row an AI action is chained through", (NOW,))
# the workspace controls
check(db17, "INSERT INTO AiWorkspaceSettings(WorkspaceId,Paused,OptedOut,LastChangedByUserId,LastChangedAt) VALUES('default',1,0,'rte',?)", True, "the workspace is paused", (NOW,))
check(db17, "INSERT INTO AiWorkspaceSettings(WorkspaceId,Paused) VALUES('default',0)", False, "two settings rows for one workspace", expect="UNIQUE")
check(db17, "INSERT INTO AiWorkspaceSettings(WorkspaceId,Paused) VALUES('nope',0)", False, "settings for a workspace that does not exist", expect="FOREIGN KEY")
check(db17, "INSERT INTO AiWorkspaceSettings(WorkspaceId,OptedOut) VALUES('w2',2)", False, "an opt-out that is not 0 or 1", expect="CHECK")
check(db17, "UPDATE AiWorkspaceSettings SET Paused=0, OptedOut=1, Version=2 WHERE WorkspaceId='default'", True, "the controls change (they are mutable, audited by the service)")
check(db17, "DELETE FROM Workspaces WHERE Id='w2'", False, "a workspace with AI actions deleted", expect="FOREIGN KEY")

# ---- AI allowance, usage ledger and caps (REOS-185, D57, D58): the allowance of a month, the ledger of every call, credit packs ----
print("\nAI allowance: periods, the usage ledger, credit packs, and the caps the database backs up (D57, D58, REOS-185)")
db18 = db_fresh()
db18.executescript(f"""
INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('out','out@x.com','Outsider','Viewer');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','out','Viewer','{NOW}');
""")
PER = ("INSERT INTO AiAllowancePeriods(Id,WorkspaceId,PeriodStart,PeriodEnd,IncludedMicroUsd,SoftCapPercent,ChatSharePercent,OpenedAt) VALUES(?,?,?,?,?,?,?,?)")
check(db18, PER, True, "a workspace's month opens with its included allowance (3 USD)", ('p1', 'default', '2026-11-01', '2026-12-01', 3000000, 80, 50, NOW))
assert_true(db18.execute("SELECT UsedMicroUsd, ReservedMicroUsd, PackMicroUsd, Version FROM AiAllowancePeriods WHERE Id='p1'").fetchone() == (0, 0, 0, 1), "a new period has used nothing")
check(db18, PER, False, "a second period for the same workspace and month", ('p1b', 'default', '2026-11-01', '2026-12-01', 3000000, 80, 50, NOW), expect="UNIQUE")
check(db18, PER, True, "the next month is a new period (this is how the allowance resets)", ('p2', 'default', '2026-12-01', '2027-01-01', 3000000, 80, 50, NOW))
check(db18, PER, True, "another workspace has its own period for the same month", ('p3', 'w2', '2026-11-01', '2026-12-01', 3000000, 80, 50, NOW))
check(db18, PER, False, "a period that does not start on the first", ('p4', 'default', '2027-01-15', '2027-02-01', 3000000, 80, 50, NOW), expect="CHECK")
check(db18, PER, False, "a period that ends before it starts", ('p4', 'default', '2027-02-01', '2027-01-01', 3000000, 80, 50, NOW), expect="CHECK")
check(db18, PER, False, "a negative allowance", ('p4', 'default', '2027-01-01', '2027-02-01', -1, 80, 50, NOW), expect="CHECK")
check(db18, PER, False, "a soft cap of 0 percent", ('p4', 'default', '2027-01-01', '2027-02-01', 100, 0, 50, NOW), expect="CHECK")
check(db18, PER, False, "a chat share over 100 percent", ('p4', 'default', '2027-01-01', '2027-02-01', 100, 80, 101, NOW), expect="CHECK")
check(db18, PER, False, "a period for a workspace that does not exist", ('p4', 'nope', '2027-01-01', '2027-02-01', 100, 80, 50, NOW), expect="FOREIGN KEY")
check(db18, "UPDATE AiAllowancePeriods SET WorkspaceId='w2' WHERE Id='p2'", False, "a period moved to another workspace", expect="cannot move to another workspace")
check(db18, "UPDATE AiAllowancePeriods SET IncludedMicroUsd=9000000 WHERE Id='p1'", False, "the included allowance edited after the month opened", expect="fixed when the period opens")
check(db18, "UPDATE AiAllowancePeriods SET SoftCapPercent=100 WHERE Id='p1'", False, "the soft cap edited after the month opened", expect="fixed when the period opens")
check(db18, "UPDATE AiAllowancePeriods SET PeriodEnd='2027-03-01' WHERE Id='p1'", False, "the period dates edited", expect="fixed when the period opens")
# reserving: the reservation may not take the period over its allowance, chat is capped first
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=1000000, Version=2 WHERE Id='p1'", True, "1 USD reserved for a call in flight")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=3000001 WHERE Id='p1'", False, "a reservation that takes the month over its allowance", expect="allowance for this period is used up")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=3000000 WHERE Id='p1'", True, "a reservation that takes it exactly to the allowance")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=0, UsedMicroUsd=3500000 WHERE Id='p1'", True, "a call that cost more than its estimate settles (the truth is recorded, not refused)")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=1 WHERE Id='p1'", False, "any new reservation once the month is over its allowance", expect="allowance for this period is used up")
check(db18, "UPDATE AiAllowancePeriods SET UsedMicroUsd=100 WHERE Id='p1'", False, "usage turned back down", expect="never go down")
check(db18, "UPDATE AiAllowancePeriods SET ChatUsedMicroUsd=4000000 WHERE Id='p1'", False, "chat usage above all usage", expect="CHECK")
check(db18, "UPDATE AiAllowancePeriods SET PackMicroUsd=2000000 WHERE Id='p1'", True, "a 2 USD credit pack raises the allowance")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=1000000 WHERE Id='p1'", True, "calls are allowed again after the pack")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=0 WHERE Id='p1'", True, "the reservation is released")
check(db18, "UPDATE AiAllowancePeriods SET PackMicroUsd=1000000 WHERE Id='p1'", False, "a pack taken away", expect="never go down")
db18.execute("UPDATE AiAllowancePeriods SET ReservedMicroUsd=0, UsedMicroUsd=0, ChatUsedMicroUsd=0 WHERE Id='p3'")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=1500000, ChatReservedMicroUsd=1500000 WHERE Id='p3'", True, "chat reserves 1.5 USD (exactly its 50 percent share)")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=1500001, ChatReservedMicroUsd=1500001 WHERE Id='p3'", False, "chat reserves beyond its share", expect="Chat is capped first")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=2400000 WHERE Id='p3'", True, "a draft (not chat) goes on past the chat share, up to the allowance")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=2400000, ChatReservedMicroUsd=0 WHERE Id='p3'", True, "chat's reservation is released")
db18.execute("UPDATE AiAllowancePeriods SET ChatReservedMicroUsd=0, ReservedMicroUsd=0 WHERE Id='p3'")
db18.execute("UPDATE AiAllowancePeriods SET ReservedMicroUsd=2400000 WHERE Id='p3'")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=2400001, ChatReservedMicroUsd=1 WHERE Id='p3'", False, "chat when the soft cap (80 percent) is reached, though its own share is free", expect="Chat is capped first")
check(db18, "UPDATE AiAllowancePeriods SET ReservedMicroUsd=2500000 WHERE Id='p3'", True, "a draft past the soft cap still runs")
check(db18, "DELETE FROM AiAllowancePeriods WHERE Id='p2'", False, "an allowance period deleted", expect="kept for the record")

LED = ("INSERT INTO AiUsageLedger(Id,WorkspaceId,PeriodId,Feature,Class,Model,RequestedByUserId,State,RefusalReason,ReservedMicroUsd,CostMicroUsd,InputTokens,OutputTokens,AiActionId,ReservedAt,SettledAt) "
       "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def led(i, ws='default', period='p1', feature='risk-score', cls='Standard', user='rte', status='Reserved', why=None, res=1000, cost=0, tin=0, tout=0, act=None, at=None):
    return (i, ws, period, feature, cls, 'small-model', user, status, why, res if status != 'Refused' else 0, cost, tin, tout, act, NOW, at if at is not None else (None if status == 'Reserved' else NOW))
db18.execute("INSERT INTO AiActions(Id,WorkspaceId,Feature,Provider,Model,PromptTemplateVersion,InputRefsJson,InputHash,Outcome,OutputText,OutputHash,RequestedByUserId,RequestedAt,Decision) VALUES('x1','default','risk-score','fake','small-model','untracked','[]',?,'Completed','Draft',?,'rte',?,'Pending')", ('d' * 64, 'a' * 64, NOW))
db18.execute("INSERT INTO AiActions(Id,WorkspaceId,Feature,Provider,Model,PromptTemplateVersion,InputRefsJson,InputHash,Outcome,Detail,RequestedByUserId,RequestedAt,Decision) VALUES('x2','default','chat','fake','small-model','untracked','[]',?,'Blocked','allowance',NULL,?,'NotApplicable')", ('d' * 64, NOW))
check(db18, LED, True, "a call reserves its worst-case cost", led('l1'))
check(db18, LED, False, "a reservation of nothing", led('l0', res=0), expect="CHECK")
check(db18, LED, False, "an unknown class", led('l0', cls='Bulk'), expect="CHECK")
check(db18, LED, False, "an entry by a person outside the workspace", led('l0', user='out'), expect="person who asked is not a member")
check(db18, LED, False, "an entry against another workspace's period", led('l0', period='p3'), expect="belongs to another workspace")
check(db18, LED, False, "a refused entry with no reason", led('l0', status='Refused', act='x2'), expect="CHECK")
check(db18, LED, False, "a reason on an entry that was not refused", led('l0', why='HardCap'), expect="CHECK")
check(db18, LED, False, "a reserved entry that already has a settlement time", led('l0', at=NOW), expect="CHECK")
check(db18, LED, False, "a reservation that already has a cost", led('l0', cost=5), expect="CHECK")
check(db18, "UPDATE AiUsageLedger SET State='Settled', CostMicroUsd=420, InputTokens=1000, OutputTokens=300, AiActionId='x1', SettledAt=?, Version=2 WHERE Id='l1'", True, "the call settles with its real cost and its audit-trail record", (NOW,))
check(db18, "UPDATE AiUsageLedger SET CostMicroUsd=1 WHERE Id='l1'", False, "a settled cost edited", expect="settled AI usage entry is final")
check(db18, "UPDATE AiUsageLedger SET State='Released' WHERE Id='l1'", False, "a settled entry released", expect="settled AI usage entry is final")
check(db18, "UPDATE AiUsageLedger SET Feature='chat' WHERE Id='l1'", False, "a settled entry re-labelled", expect="settled AI usage entry is final")
check(db18, "DELETE FROM AiUsageLedger WHERE Id='l1'", False, "a ledger entry deleted", expect="kept for the record")
db18.execute(LED, led('l2'))
check(db18, "UPDATE AiUsageLedger SET Feature='chat' WHERE Id='l2'", False, "an in-flight entry re-labelled", expect="does not change once written")
check(db18, "UPDATE AiUsageLedger SET ReservedMicroUsd=1 WHERE Id='l2'", False, "the reserved amount rewritten", expect="does not change once written")
check(db18, "UPDATE AiUsageLedger SET RequestedByUserId='rm' WHERE Id='l2'", False, "the requester rewritten", expect="does not change once written")
check(db18, "UPDATE AiUsageLedger SET WorkspaceId='w2' WHERE Id='l2'", False, "an entry moved to another workspace", expect="cannot move to another workspace")
check(db18, "UPDATE AiUsageLedger SET State='Settled', CostMicroUsd=5, SettledAt=? WHERE Id='l2'", False, "a settled entry with no audit-trail record", (NOW,), expect="CHECK")
check(db18, "UPDATE AiUsageLedger SET State='Settled', CostMicroUsd=5, SettledAt=?, AiActionId='nope' WHERE Id='l2'", False, "a settlement that names an action that does not exist", (NOW,), expect="AI action belongs to another workspace")
check(db18, "UPDATE AiUsageLedger SET State='Released', CostMicroUsd=5, SettledAt=? WHERE Id='l2'", False, "a released entry that is charged", (NOW,), expect="CHECK")
check(db18, "UPDATE AiUsageLedger SET State='Released', SettledAt=? WHERE Id='l2'", True, "a failed call releases its reservation: nothing is charged", (NOW,))
check(db18, LED, True, "a call refused by the hard cap is a ledger entry too (no cost)", led('l3', status='Refused', why='HardCap', act='x2', feature='chat', cls='Chat', user=None))
check(db18, LED, True, "a call refused by the rate limit", led('l4', status='Refused', why='RateLimit', act='x2'))
check(db18, LED, False, "a refusal for a reason that is not a cap", led('l5', status='Refused', why='Boredom', act='x2'), expect="CHECK")
check(db18, LED, True, "a scheduled run has no person (the system)", led('l6', user=None))

PACK = "INSERT INTO AiCreditPacks(Id,WorkspaceId,PeriodId,MicroUsd,Source,Reference,Note,GrantedByUserId,GrantedAt) VALUES(?,?,?,?,?,?,?,?,?)"
check(db18, PACK, True, "a credit pack of 5 USD granted into the month", ('k1', 'default', 'p1', 5000000, 'Manual', None, 'Launch pack', 'rte', NOW))
check(db18, PACK, True, "a pack bought through billing, with its reference", ('k2', 'default', 'p1', 5000000, 'Billing', 'inv-1001', None, None, NOW))
check(db18, PACK, False, "the same billing purchase granted twice", ('k3', 'default', 'p1', 5000000, 'Billing', 'inv-1001', None, None, NOW), expect="UNIQUE")
check(db18, PACK, True, "two manual packs without a reference", ('k4', 'default', 'p1', 1000000, 'Manual', None, None, 'rte', NOW))
check(db18, PACK, False, "a pack of nothing", ('k5', 'default', 'p1', 0, 'Manual', None, None, 'rte', NOW), expect="CHECK")
check(db18, PACK, False, "a pack from an unknown source", ('k5', 'default', 'p1', 100, 'Gift', None, None, 'rte', NOW), expect="CHECK")
check(db18, PACK, False, "a pack granted by someone outside the workspace", ('k5', 'w2', 'p3', 100, 'Manual', None, None, 'rte', NOW), expect="person who granted the pack is not a member")
check(db18, PACK, False, "a pack for another workspace's period", ('k5', 'w2', 'p1', 100, 'Manual', None, None, 'out', NOW), expect="belongs to another workspace")
check(db18, "UPDATE AiCreditPacks SET MicroUsd=1 WHERE Id='k1'", False, "a credit pack edited", expect="never changes once granted")
check(db18, "UPDATE AiCreditPacks SET WorkspaceId='w2' WHERE Id='k1'", False, "a credit pack moved to another workspace", expect="never changes once granted")
check(db18, "DELETE FROM AiCreditPacks WHERE Id='k1'", False, "a credit pack deleted", expect="kept for the record")
check(db18, "DELETE FROM Workspaces WHERE Id='w2'", False, "a workspace with AI usage deleted", expect="FOREIGN KEY")

# >>> UPGRADE 019 (REOS-167, D61): email delivery. Own block so a merge with another session's tests is a paste. >>>
print("\nEmail delivery: the outbox and send log, the suppression list and per-person channel preferences (D61, REOS-167)")
db19 = db_fresh()
db19.executescript(f"""
INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('out','out@x.com','Outsider','Viewer');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','out','Viewer','{NOW}');
""")
EM = ("INSERT INTO EmailOutbox(Id,WorkspaceId,UserId,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,SentAt,BouncedAt,FinishedAt,CreatedAt,DedupKey) "
      "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def em(i, ws='default', user='rte', to='rte@x.com', cat='ApprovalRequested', subj='Approval requested', st='Pending', na='2026-10-21T14:00:00Z', sent=None, bounced=None, fin=None, dedup=None, text='Open it'):
    return (i, ws, user, to, cat, subj, text, '<p>Open it</p>', st, na, sent, bounced, fin, NOW, dedup)
check(db19, EM, True, "a pending email with its next attempt time", em('m1'))
check(db19, EM, True, "a test email to an address typed by an administrator (no person)", em('m2', user=None, to='ops@example.com', cat='Test'))
check(db19, EM, False, "a pending email without a next attempt time", em('mx', na=None), expect="CHECK")
check(db19, EM, False, "a pending email that is already finished", em('mx', fin=NOW), expect="CHECK")
check(db19, EM, False, "a sent email without SentAt", em('mx', st='Sent', na=None, fin=NOW), expect="CHECK")
check(db19, EM, True, "a sent email with its time", em('m3', st='Sent', na=None, sent=NOW, fin=NOW))
check(db19, EM, False, "a bounced email without BouncedAt", em('mx', st='Bounced', na=None, fin=NOW), expect="CHECK")
check(db19, EM, False, "a status outside the five", em('mx', st='Lost', na=None, fin=NOW), expect="CHECK")
check(db19, EM, False, "a category outside the six", em('mx', cat='Marketing'), expect="CHECK")
check(db19, EM, False, "an address without an @", em('mx', to='nobody'), expect="CHECK")
check(db19, EM, False, "an address with a space", em('mx', to='a b@x.com'), expect="CHECK")
check(db19, EM, False, "two addresses in one", em('mx', to='a@x.com,b@x.com'), expect="CHECK")
check(db19, EM, False, "a subject with a line break (header injection)", em('mx', subj='Hi\nBcc: x@y.com'), expect="CHECK")
check(db19, EM, False, "an empty body", em('mx', text=''), expect="CHECK")
check(db19, EM, False, "an email to a person who is not in the workspace", em('mx', ws='default', user='out'), expect="recipient is not a member")
check(db19, EM, True, "the same person in the workspace they belong to", em('m4', ws='w2', user='out', to='out@x.com'))
check(db19, EM, True, "a digest with its dedup key", em('d1', cat='DailyDigest', dedup='digest:rte:20261127'))
check(db19, EM, False, "the same digest twice for one day", em('d2', cat='DailyDigest', dedup='digest:rte:20261127'), expect="UNIQUE")
check(db19, EM, True, "the same key in another workspace is a different message", em('d3', ws='w2', user='out', to='out@x.com', cat='DailyDigest', dedup='digest:rte:20261127'))
# a queued message never changes; its delivery state does
check(db19, "UPDATE EmailOutbox SET Subject='Other' WHERE Id='m1'", False, "a queued subject rewritten", expect="queued email does not change")
check(db19, "UPDATE EmailOutbox SET ToAddress='evil@example.com' WHERE Id='m1'", False, "a queued recipient address rewritten", expect="queued email does not change")
check(db19, "UPDATE EmailOutbox SET BodyText='Other' WHERE Id='m1'", False, "a queued body rewritten", expect="queued email does not change")
check(db19, "UPDATE EmailOutbox SET UserId='rm' WHERE Id='m1'", False, "a message moved to another person", expect="cannot move to another workspace")
check(db19, "UPDATE EmailOutbox SET WorkspaceId='w2' WHERE Id='m1'", False, "a message moved to another workspace", expect="cannot move to another workspace")
check(db19, "UPDATE EmailOutbox SET AttemptCount=1, LastAttemptAt=?, LastError='421 try later', NextAttemptAt='2026-10-21T14:05:00Z' WHERE Id='m1'", True, "a failed attempt schedules the next", (NOW,))
check(db19, "UPDATE EmailOutbox SET Status='Sent', NextAttemptAt=NULL, SentAt=?, FinishedAt=?, Provider='fake', ProviderMessageId='pm-1' WHERE Id='m1'", True, "a pending email becomes sent", (NOW, NOW))
check(db19, "UPDATE EmailOutbox SET Status='Bounced', BouncedAt=?, LastError='550 no such user' WHERE Id='m1'", True, "a sent email is later marked bounced (the bounce arrives after the provider accepted it)", (NOW,))
check(db19, "UPDATE EmailOutbox SET Status='Sent' WHERE Id='m1'", False, "a bounced email put back to sent", expect="finished email does not change state again")
check(db19, "UPDATE EmailOutbox SET Status='Pending', NextAttemptAt='2026-10-21T15:00:00Z', FinishedAt=NULL WHERE Id='m3'", False, "a sent email put back to pending", expect="finished email does not change state again")
check(db19, "UPDATE EmailOutbox SET Status='Suppressed', NextAttemptAt=NULL, FinishedAt=? WHERE Id='m2'", True, "a pending email is suppressed", (NOW,))
check(db19, "UPDATE EmailOutbox SET Status='Pending', NextAttemptAt='2026-10-21T15:00:00Z', FinishedAt=NULL WHERE Id='m2'", False, "a suppressed email put back to pending", expect="finished email does not change state again")
check(db19, "UPDATE EmailOutbox SET Status='DeadLetter', NextAttemptAt=NULL, FinishedAt=? WHERE Id='m4'", True, "an email is dead-lettered after its attempts", (NOW,))
check(db19, "UPDATE EmailOutbox SET Status='Sent', SentAt=? WHERE Id='m4'", False, "a dead letter marked sent", (NOW,), expect="finished email does not change state again")
# the suppression list
SU = "INSERT INTO EmailSuppressions(Id,WorkspaceId,Address,Reason,Detail,CreatedAt) VALUES(?,?,?,?,?,?)"
check(db19, SU, True, "a hard bounce is suppressed", ('s1', 'default', 'Gone@Example.com', 'Bounce', '550 no such user', NOW))
check(db19, SU, False, "the same address again, in other capitals", ('s2', 'default', 'gone@example.com', 'Complaint', None, NOW), expect="UNIQUE")
check(db19, SU, True, "the same address in another workspace", ('s3', 'w2', 'gone@example.com', 'Complaint', None, NOW))
check(db19, SU, False, "a reason outside the three", ('s4', 'default', 'x@example.com', 'Dislike', None, NOW), expect="CHECK")
check(db19, SU, False, "an address that is not an address", ('s4', 'default', 'x example', 'Manual', None, NOW), expect="CHECK")
check(db19, "UPDATE EmailSuppressions SET WorkspaceId='w2' WHERE Id='s1'", False, "a suppression moved to another workspace", expect="cannot move to another workspace")
check(db19, "DELETE FROM EmailSuppressions WHERE Id='s3'", True, "an administrator lifts a suppression")
# preferences
NP = "INSERT INTO NotificationPreferences(Id,WorkspaceId,UserId,Category,Channel,Mode,UpdatedAt) VALUES(?,?,?,?,?,?,?)"
check(db19, NP, True, "email for escalations in the daily digest", ('p1', 'default', 'rte', 'EscalationLevel1', 'Email', 'Daily', NOW))
check(db19, NP, False, "the same person, kind and channel twice", ('p2', 'default', 'rte', 'EscalationLevel1', 'Email', 'Off', NOW), expect="UNIQUE")
check(db19, NP, False, "a team webhook in a daily digest (digest is email only)", ('p2', 'default', 'rte', 'DecisionMade', 'Webhook', 'Daily', NOW), expect="CHECK")
check(db19, NP, True, "the team webhook off", ('p3', 'default', 'rte', 'DecisionMade', 'Webhook', 'Off', NOW))
check(db19, NP, False, "the inbox as a channel (it is always on, so it has no preference)", ('p4', 'default', 'rte', 'DecisionMade', 'Inbox', 'Off', NOW), expect="CHECK")
check(db19, NP, False, "a kind outside the four", ('p4', 'default', 'rte', 'StepLate', 'Email', 'Off', NOW), expect="CHECK")
check(db19, NP, False, "a mode outside the three", ('p4', 'default', 'rte', 'DecisionMade', 'Email', 'Sometimes', NOW), expect="CHECK")
check(db19, NP, False, "a preference for a person who is not in the workspace", ('p4', 'default', 'out', 'DecisionMade', 'Email', 'Off', NOW), expect="person is not a member")
check(db19, "UPDATE NotificationPreferences SET WorkspaceId='w2' WHERE Id='p1'", False, "a preference moved to another workspace", expect="cannot move to another workspace")
check(db19, "UPDATE NotificationPreferences SET Mode='Immediate', Version=2 WHERE Id='p1'", True, "a preference changed")
check(db19, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al19','Notifications','DeliveryFailed','fp19','gone@example.com is undeliverable',?,?)", True, "an undeliverable address can be raised as a sync alert", (NOW, NOW))
# <<< UPGRADE 019 <<<

# >>> UPGRADE 020 (REOS-178): CAB meeting scheduling. Own block so a merge with another session's tests is a paste. >>>
print("\nCAB meeting scheduling: series, responses to invitations, invitation email (REOS-178)")
db20 = db_fresh()
db20.executescript(f"""
INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('out','out@x.com','Outsider','Viewer');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','out','Viewer','{NOW}');
""")
SE = "INSERT INTO CabMeetingSeries(Id,WorkspaceId,Pattern,OccurrenceCount,FirstStartsAt,DurationMinutes,ChairUserId,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?)"
def se(i, ws='default', pat='Weekly', n=8, mins=60, chair='rte'):
    return (i, ws, pat, n, '2026-12-01T15:00:00Z', mins, chair, chair, NOW)
check(db20, SE, True, "a weekly series of eight", se('s1'))
check(db20, SE, True, "a series every two weeks", se('s2', pat='Every2Weeks', n=12))
check(db20, SE, False, "a pattern outside the fixed set (no custom recurrence)", se('sx', pat='Daily'), expect="CHECK")
check(db20, SE, False, "a count outside the fixed set", se('sx', n=7), expect="CHECK")
check(db20, SE, False, "a meeting of zero minutes", se('sx', mins=0), expect="CHECK")
check(db20, SE, False, "a series chaired by someone outside the workspace", se('sx', chair='out'), expect="chair is not a member")
check(db20, "UPDATE CabMeetingSeries SET WorkspaceId='w2' WHERE Id='s1'", False, "a series moved to another workspace", expect="cannot move to another workspace")
CM = "INSERT INTO CabMeetings(Id,WorkspaceId,Title,StartsAt,EndsAt,ChairUserId,CreatedByUserId,CreatedAt,SeriesId,SeriesIndex) VALUES(?,?,?,?,?,?,?,?,?,?)"
def cm(i, ws='default', series=None, idx=None, chair='rte'):
    return (i, ws, 'CAB', '2026-12-01T15:00:00Z', '2026-12-01T16:00:00Z', chair, chair, NOW, series, idx)
check(db20, CM, True, "the first meeting of a series", cm('m1', series='s1', idx=1))
check(db20, CM, True, "the second", cm('m2', series='s1', idx=2))
check(db20, CM, False, "the same place in a series twice", cm('mx', series='s1', idx=2), expect="UNIQUE")
check(db20, CM, False, "a place before the first", cm('mx', series='s1', idx=0), expect="CHECK")
check(db20, CM, True, "a single meeting (no series)", cm('m3'))
check(db20, CM, True, "two single meetings do not clash on the empty place", cm('m4'))
check(db20, CM, False, "a meeting in a series of another workspace", cm('mx', ws='w2', series='s1', idx=3, chair='out'), expect="series belongs to another workspace")
check(db20, "UPDATE CabMeetings SET SeriesId=NULL, SeriesIndex=NULL WHERE Id='m1'", False, "a meeting taken out of its series", expect="keeps its place in its series")
check(db20, "UPDATE CabMeetings SET SeriesIndex=9 WHERE Id='m1'", False, "a meeting renumbered inside its series", expect="keeps its place in its series")
check(db20, "UPDATE CabMeetings SET StartsAt='2026-12-02T15:00:00Z', EndsAt='2026-12-02T16:00:00Z', Version=2 WHERE Id='m1'", True, "one meeting of a series moved alone")
db20.execute("INSERT INTO CabAttendees(MeetingId,UserId) VALUES('m1','rte')")
CR = "UPDATE CabAttendees SET Response=?, RespondedAt=?, Version=Version+1 WHERE MeetingId='m1' AND UserId='rte'"
check(db20, "SELECT Response FROM CabAttendees WHERE MeetingId='m1'", True, "a new attendee has not responded")
check(db20, CR, False, "a response without the time it was given", ('Accepted', None), expect="carries the time")
check(db20, CR, False, "a response outside the four", ('Maybe', NOW), expect="CHECK")
check(db20, CR, True, "accepted", ('Accepted', NOW))
check(db20, CR, True, "changed to tentative", ('Tentative', NOW))
check(db20, CR, True, "changed to declined", ('Declined', NOW))
db20.execute("UPDATE CabMeetings SET Status='Cancelled' WHERE Id='m1'")
check(db20, CR, False, "a response to a cancelled meeting", ('Accepted', NOW), expect="takes no more responses")
check(db20, "UPDATE CabAttendees SET Attendance='Absent' WHERE MeetingId='m1' AND UserId='rte'", True, "the roll can still be marked after the meeting (that is Attendance, not Response)")
EO = "INSERT INTO EmailOutbox(Id,UserId,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,CreatedAt,EntityType,EntityId,DedupKey) VALUES(?,'rte','rte@x.com',?,'Subject','Body','<p>Body</p>','Pending',?,?,'CabMeeting','m2',?)"
check(db20, EO, True, "a CAB invitation queued for the person", ('e1', 'CabInvitation', NOW, NOW, 'cab:m2:rte:1'))
check(db20, EO, False, "the same invitation queued twice (idempotent by its key)", ('e2', 'CabInvitation', NOW, NOW, 'cab:m2:rte:1'), expect="UNIQUE")
check(db20, EO, False, "a category that does not exist", ('e3', 'CabNagging', NOW, NOW, None), expect="CHECK")
# <<< UPGRADE 020 <<<
# >>> UPGRADE 021 (REOS-166, D61): inbound webhooks. Own block so a merge with another session's tests is a paste. >>>
print("\nInbound webhooks: receiver endpoints and the verified-delivery record / dead-letter queue (D61, REOS-166)")
db21 = db_fresh()
db21.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
""")
IE = "INSERT INTO InboundWebhookEndpoints(Id,WorkspaceId,Name,Source,Status,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,'rte',?)"
check(db21, IE, True, "a GitHub endpoint", ('ie1', 'default', 'GitHub main', 'GitHub', 'Active', NOW))
check(db21, IE, True, "the same name in another workspace", ('ie2', 'w2', 'GitHub main', 'GitHub', 'Active', NOW))
check(db21, IE, False, "the same name twice in a workspace", ('ie3', 'default', 'GitHub main', 'Jenkins', 'Active', NOW), expect="UNIQUE")
check(db21, IE, False, "a source outside the five", ('ie3', 'default', 'Other', 'GitLab', 'Active', NOW), expect="CHECK")
check(db21, IE, True, "a Jira endpoint (UPGRADE 022)", ('ie4', 'default', 'Jira Cloud', 'Jira', 'Active', NOW))
check(db21, IE, False, "a status outside Active/Paused", ('ie3', 'default', 'Other', 'Jenkins', 'Deleted', NOW), expect="CHECK")
check(db21, IE, False, "a blank name", ('ie3', 'default', '   ', 'Jenkins', 'Active', NOW), expect="CHECK")
check(db21, "UPDATE InboundWebhookEndpoints SET WorkspaceId='w2' WHERE Id='ie1'", False, "an endpoint moved to another workspace", expect="cannot move to another workspace")
ID = ("INSERT INTO InboundWebhookDeliveries(Id,EndpointId,WorkspaceId,SenderDeliveryId,EventType,BodySha256,BodyBytes,PayloadJson,Status,Outcome,ErrorGuard,ErrorMessage,ReceivedAt,ProcessedAt) "
      "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
H1 = 'a' * 64
def idl(i, ep='ie1', ws='default', did='d1', et='deployment_status', h=H1, payload=None, st='Processed', out='Deployment gh-1: Created', eg=None, em_=None, proc=NOW):
    return (i, ep, ws, did, et, h, 10, payload, st, out, eg, em_, NOW, proc)
check(db21, ID, True, "a processed delivery", idl('x1'))
check(db21, ID, False, "the same sender delivery id twice on one endpoint", idl('x2'), expect="UNIQUE")
check(db21, ID, True, "the same sender delivery id on another endpoint", idl('x3', ep='ie2', ws='w2'))
check(db21, ID, False, "a delivery stored under another workspace than its endpoint", idl('x4', ws='w2', did='d4'), expect="belongs to another workspace")
check(db21, ID, False, "a delivery id with a space", idl('x5', did='a b'), expect="CHECK")
check(db21, ID, False, "a body hash that is not 64 hex", idl('x5', did='d5', h='zz'), expect="CHECK")
check(db21, ID, False, "a processed delivery that keeps its body", idl('x5', did='d5', payload='{}'), expect="CHECK")
check(db21, ID, False, "a dead letter without a reason", idl('x5', did='d5', st='DeadLetter', proc=None), expect="CHECK")
check(db21, ID, False, "a dead letter that already has a processed time", idl('x5', did='d5', st='DeadLetter', em_='no such service'), expect="CHECK")
check(db21, ID, True, "a dead letter keeps its body and reason", idl('x6', did='d6', st='DeadLetter', payload='{"a":1}', eg='UnknownService', em_='No service with the key "x" is in the catalog', proc=None, out=None))
check(db21, "UPDATE InboundWebhookDeliveries SET BodySha256=? WHERE Id='x6'", False, "a received body hash rewritten", ('b' * 64,), expect="received webhook event does not change")
check(db21, "UPDATE InboundWebhookDeliveries SET SenderDeliveryId='other' WHERE Id='x6'", False, "a sender delivery id rewritten", expect="received webhook event does not change")
check(db21, "UPDATE InboundWebhookDeliveries SET EndpointId='ie2' WHERE Id='x6'", False, "a delivery moved to another endpoint", expect="cannot move to another workspace")
check(db21, "UPDATE InboundWebhookDeliveries SET AttemptCount=2, DuplicateCount=1 WHERE Id='x6'", True, "a retry and a repeat are counted")
check(db21, "UPDATE InboundWebhookDeliveries SET Status='Processed', PayloadJson=NULL, ErrorGuard=NULL, ErrorMessage=NULL, ProcessedAt=?, Outcome='Deployment gh-6: Created' WHERE Id='x6'", True, "a dead letter is processed on retry", (NOW,))
check(db21, "UPDATE InboundWebhookDeliveries SET Status='DeadLetter', ErrorMessage='x', ProcessedAt=NULL WHERE Id='x6'", False, "a processed delivery sent back to dead letter", expect="does not change state again")
check(db21, "UPDATE InboundWebhookDeliveries SET Status='DeadLetter', ErrorMessage='x', ProcessedAt=NULL WHERE Id='x1'", False, "a processed delivery turned into a dead letter", expect="does not change state again")
check(db21, "DELETE FROM InboundWebhookEndpoints WHERE Id='ie2'", True, "deleting an endpoint removes its delivery record")
assert_true(db21.execute("SELECT COUNT(*) FROM InboundWebhookDeliveries WHERE Id='x3'").fetchone() == (0,), "the cascade removed the other endpoint's deliveries")
check(db21, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al21','Webhook','AuthFailed','fp21','A forged inbound webhook was refused',?,?)", True, "a refused inbound request can be raised as a sync alert", (NOW, NOW))
# <<< UPGRADE 021 <<<
# >>> UPGRADE 022 (REOS-168, D61): Jira write-back. Own block so a merge with another session's tests is a paste. >>>
print("\nJira write-back: the opt-in settings and the queue / idempotency record (D61, REOS-168)")
db22 = db_fresh()
db22.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30','{NOW}','{NOW}','w2');
""")
H22 = 'a' * 64
H22B = 'b' * 64
WB = ("INSERT INTO JiraWritebacks(Id,WorkspaceId,ReleaseTrainId,IssueKey,Kind,DesiredValue,DesiredHash,Status,ApprovedByUserId,ApprovedAt,AppliedHash,AppliedAt,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)")
def wb(i, issue='PAY-1', kind='Comment', status='Pending', by=None, at=None, ws='default', train='t1', applied=None, applied_at=None, value='hello', h=H22):
    return (i, ws, train, issue, kind, value, h, status, by, at, applied, applied_at, NOW)
check(db22, "INSERT INTO JiraWritebackSettings(WorkspaceId) VALUES('default')", True, "a settings row defaults to write-back OFF with approval required")
assert_true(db22.execute("SELECT WriteEnabled, RequireApproval, WriteStatus, WriteFixVersion, WriteComment FROM JiraWritebackSettings").fetchone() == (0, 1, 1, 1, 1), "the defaults: off, approval required, all three writes on")
check(db22, "INSERT INTO JiraWritebackSettings(WorkspaceId,RequireApproval) VALUES('w2',2)", False, "approval flag outside 0/1", expect="CHECK")
check(db22, "INSERT INTO JiraWritebackSettings(WorkspaceId,WriteEnabled) VALUES('w2',1)", False, "write-back on without who and when", expect="CHECK")
check(db22, "UPDATE JiraWritebackSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", False, "settings moved to another workspace", expect="cannot move to another workspace")
check(db22, WB, True, "a write-back queued Pending", wb('w1'))
check(db22, WB, False, "the same issue and kind twice for one release", wb('w2'), expect="UNIQUE")
check(db22, WB, True, "the same issue with another kind", wb('w3', kind='Status', value='Gated'))
check(db22, WB, False, "an issue key that is not a key", wb('w4', issue='pay 1'), expect="CHECK")
check(db22, WB, False, "a kind outside the three", wb('w4', kind='Transition'), expect="CHECK")
check(db22, WB, False, "an empty value", wb('w4', issue='PAY-4', value=''), expect="CHECK")
check(db22, WB, False, "a hash that is not 64 hex", wb('w4', issue='PAY-4', h='zz'), expect="CHECK")
check(db22, WB, False, "Pending but already approved", wb('w4', issue='PAY-4', status='Pending', by='rte', at=NOW), expect="CHECK")
check(db22, WB, False, "Approved without an approval time", wb('w4', issue='PAY-4', status='Approved', by='rte'), expect="CHECK")
check(db22, WB, False, "Applied with another hash than the desired one", wb('w4', issue='PAY-4', status='Applied', by='rte', at=NOW, applied=H22B, applied_at=NOW), expect="CHECK")
check(db22, WB, False, "a write-back for a release of another workspace", wb('w4', issue='PAY-4', train='tw2'), expect="belongs to another workspace")
check(db22, "UPDATE JiraWritebacks SET IssueKey='PAY-9' WHERE Id='w1'", False, "a write-back's issue changed", expect="keeps its release, its issue and its kind")
check(db22, "UPDATE JiraWritebacks SET Kind='Status' WHERE Id='w1'", False, "a write-back's kind changed", expect="keeps its release, its issue and its kind")
check(db22, "UPDATE JiraWritebacks SET WorkspaceId='w2' WHERE Id='w1'", False, "a write-back moved to another workspace", expect="cannot move to another workspace")
check(db22, "UPDATE JiraWritebacks SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='w1'", True, "a person approves a write-back", (NOW,))
check(db22, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w1'", False, "applied while write-back is OFF", (NOW,), expect="switched off")
db22.execute("UPDATE JiraWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", (NOW,))
check(db22, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w3'", False, "applied without ever being approved", (NOW,), expect="only after it was approved")
check(db22, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w1'", True, "an approved write-back applied once write-back is ON", (NOW,))
check(db22, "UPDATE JiraWritebacks SET Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='later' WHERE Id='w1'", True, "a new desired value starts Pending again (the old applied hash stays)", (H22B,))
check(db22, "UPDATE JiraWritebacks SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='w1'", False, "approved with no person while approval is required", (NOW,), expect="requires a person to approve")
check(db22, WB, False, "queued Approved without a person while approval is required", wb('w5', issue='PAY-5', status='Approved', at=NOW), expect="requires a person to approve")
db22.execute("UPDATE JiraWritebackSettings SET RequireApproval=0 WHERE WorkspaceId='default'")
check(db22, WB, True, "queued Approved with no person once approval is switched off", wb('w5', issue='PAY-5', status='Approved', at=NOW))
check(db22, "UPDATE JiraWritebacks SET Status='Failed', LastError='Jira refused the request (HTTP 400)' WHERE Id='w5'", True, "a write-back Jira refused for good")
check(db22, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al22','Jira','RateLimited','fp22','Jira is rate limiting write-back requests',?,?)", True, "a throttled write-back can be raised as an alert", (NOW, NOW))
# <<< UPGRADE 022 <<<
# >>> UPGRADE 023 (REOS-214, D61): executive weekly digest. Own block so a merge with another session's tests is a paste. >>>
print("\nExecutive weekly digest: opt-in settings, recipients and the send log (D61, REOS-214)")
db23 = db_fresh()
db23.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE','{NOW}');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','APAC','apac','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w3','rte','RTE','{NOW}');
INSERT INTO ExecDigestRecipients(Id,WorkspaceId,UserId,Address,CreatedByUserId,CreatedAt) VALUES('r0','w2',NULL,'board@example.com','rte','{NOW}');   -- w2 has someone to send to, so the CHECKs below are reached
""")
EDS = "INSERT INTO ExecDigestSettings(WorkspaceId,Enabled,Scope,WeekDay,SendTime,ZoneId,Subject,SenderUserId,EnabledAt) VALUES(?,?,?,?,?,?,?,?,?)"
ER = "INSERT INTO ExecDigestRecipients(Id,WorkspaceId,UserId,Address,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?)"
ES = "INSERT INTO ExecDigestSends(Id,WorkspaceId,PeriodKey,Kind,Status,Scope,SenderUserId,CreatedAt,NextAttemptAt,FinishedAt,BodyHash,BodyText,BodyHtml,Subject,RecipientCount,ScopeWorkspaceIds) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)"
check(db23, EDS, True, "a settings row, switched OFF", ('default', 0, 'Workspace', 1, '08:00', 'America/Chicago', 'Weekly release status', 'rte', None))
assert_true(db23.execute("SELECT Enabled, Scope, WeekDay, SendTime FROM ExecDigestSettings").fetchone() == (0, 'Workspace', 1, '08:00'), "the stored values are the ones given: Monday 08:00, off")
check(db23, EDS, False, "a second settings row for one workspace", ('default', 0, 'Workspace', 1, '08:00', 'UTC', 'X', 'rte', None), expect="UNIQUE")
check(db23, EDS, False, "switched on without a switch-on time", ('w2', 1, 'Workspace', 1, '08:00', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a switch-on time while off", ('w2', 0, 'Workspace', 1, '08:00', 'UTC', 'X', 'rte', NOW), expect="CHECK")
check(db23, EDS, False, "a scope outside the two", ('w2', 0, 'Everything', 1, '08:00', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a weekday of 7", ('w2', 0, 'Workspace', 7, '08:00', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a time that is not HH:MM", ('w2', 0, 'Workspace', 1, '8:00', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a time of 24:00", ('w2', 0, 'Workspace', 1, '24:00', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a minute of 60", ('w2', 0, 'Workspace', 1, '08:60', 'UTC', 'X', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a blank subject", ('w2', 0, 'Workspace', 1, '08:00', 'UTC', '   ', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a subject with a line break", ('w2', 0, 'Workspace', 1, '08:00', 'UTC', 'a\nb', 'rte', None), expect="CHECK")
check(db23, EDS, False, "a sender who is not a member of the workspace", ('w2', 0, 'Workspace', 1, '08:00', 'UTC', 'X', 'rm', None), expect="not a member")
check(db23, EDS, False, "switched on at creation with nobody to send to", ('w3', 1, 'Workspace', 1, '08:00', 'UTC', 'X', 'rte', NOW), expect="at least one recipient")
check(db23, "UPDATE ExecDigestSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", False, "settings moved to another workspace", expect="cannot move to another workspace")
check(db23, "UPDATE ExecDigestSettings SET SenderUserId='dev' WHERE WorkspaceId='default'", True, "the sender changed to another member")
check(db23, "UPDATE ExecDigestSettings SET SenderUserId='rte' WHERE WorkspaceId='default'", True, "the sender changed back")
check(db23, "UPDATE ExecDigestSettings SET SenderUserId='rm' WHERE WorkspaceId='default' AND 0", True, "no row, no change")
check(db23, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", False, "switched on with nobody to send to", (NOW,), expect="at least one recipient")
check(db23, ER, True, "a recipient who is a person of the workspace", ('r1', 'default', 'rm', None, 'rte', NOW))
check(db23, ER, True, "a recipient who is an outside address", ('r2', 'default', None, 'ceo@example.com', 'rte', NOW))
check(db23, ER, False, "the same person twice", ('r3', 'default', 'rm', None, 'rte', NOW), expect="UNIQUE")
check(db23, ER, False, "the same address twice, in other capitals", ('r3', 'default', None, 'CEO@example.com', 'rte', NOW), expect="UNIQUE")
check(db23, ER, False, "both a person and an address", ('r3', 'default', 'dev', 'a@example.com', 'rte', NOW), expect="CHECK")
check(db23, ER, False, "neither a person nor an address", ('r3', 'default', None, None, 'rte', NOW), expect="CHECK")
check(db23, ER, False, "an address with a space", ('r3', 'default', None, 'a b@example.com', 'rte', NOW), expect="CHECK")
check(db23, ER, False, "an address with two in it", ('r3', 'default', None, 'a@example.com,b@example.com', 'rte', NOW), expect="CHECK")
check(db23, ER, False, "a person who is not a member of the workspace", ('r3', 'w2', 'rm', None, 'rte', NOW), expect="not a member of this workspace")
check(db23, ER, True, "the same outside address in another workspace", ('r4', 'w2', None, 'ceo@example.com', 'rte', NOW))
check(db23, "UPDATE ExecDigestRecipients SET Address='other@example.com' WHERE Id='r2'", False, "a recipient's address changed", expect="keeps their person or address")
check(db23, "UPDATE ExecDigestRecipients SET UserId='dev', Address=NULL WHERE Id='r2'", False, "an address recipient turned into a person", expect="keeps their person or address")
check(db23, "UPDATE ExecDigestRecipients SET WorkspaceId='w2' WHERE Id='r1'", False, "a recipient moved to another workspace", expect="cannot move to another workspace")
check(db23, "UPDATE ExecDigestRecipients SET UnsubscribedAt=? WHERE Id='r2'", True, "a recipient unsubscribes", (NOW,))
check(db23, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", True, "switched on once there is a recipient who has not unsubscribed", (NOW,))
check(db23, "UPDATE ExecDigestSettings SET Enabled=0, EnabledAt=NULL WHERE WorkspaceId='default'", True, "switched off")
db23.execute("UPDATE ExecDigestRecipients SET UnsubscribedAt=? WHERE Id='r1'", (NOW,))
check(db23, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", False, "switched on when every recipient has unsubscribed", (NOW,), expect="at least one recipient")
H23 = 'c' * 64
PEND = lambda i, key, kind='Schedule': (i, 'default', key, kind, 'Pending', 'Workspace', 'rte', NOW, NOW, None, None, None, None, None, None, None)
check(db23, ES, True, "a scheduled send claimed (Pending, with a lease time)", PEND('s1', 'schedule:2026-12-07T14:00:00Z'))
check(db23, ES, False, "the same period claimed twice in one workspace (the exactly-once claim)", PEND('s2', 'schedule:2026-12-07T14:00:00Z'), expect="UNIQUE")
check(db23, ES, True, "the same period in another workspace", ('s3', 'w2', 'schedule:2026-12-07T14:00:00Z', 'Schedule', 'Pending', 'Workspace', 'rte', NOW, NOW, None, None, None, None, None, None, None))
check(db23, ES, False, "a kind outside the three", PEND('s4', 'weird:2026-12-07T14:00:00Z', 'Other'), expect="CHECK")
check(db23, ES, False, "Pending with no lease time", ('s4', 'default', 'manual:s4', 'Manual', 'Pending', 'Workspace', 'rte', NOW, None, None, None, None, None, None, None, None), expect="CHECK")
check(db23, ES, False, "Pending but already finished", ('s4', 'default', 'manual:s4', 'Manual', 'Pending', 'Workspace', 'rte', NOW, NOW, NOW, None, None, None, None, None, None), expect="CHECK")
check(db23, ES, False, "NoData with no finish time", ('s4', 'default', 'manual:s4', 'Manual', 'NoData', 'Workspace', 'rte', NOW, None, None, None, None, None, None, None, None), expect="CHECK")
check(db23, ES, False, "Queued without its stored copy", ('s4', 'default', 'manual:s4', 'Manual', 'Queued', 'Workspace', 'rte', NOW, None, NOW, None, None, None, None, 3, '["default"]'), expect="CHECK")
check(db23, ES, False, "a body hash that is not 64 hex", ('s4', 'default', 'manual:s4', 'Manual', 'Queued', 'Workspace', 'rte', NOW, None, NOW, 'zz', 't', 'h', 's', 3, '["default"]'), expect="CHECK")
check(db23, ES, False, "a scope list that is not JSON", ('s4', 'default', 'manual:s4', 'Manual', 'Queued', 'Workspace', 'rte', NOW, None, NOW, H23, 't', 'h', 's', 3, 'default'), expect="CHECK")
check(db23, "UPDATE ExecDigestSends SET PeriodKey='schedule:2026-12-14T14:00:00Z' WHERE Id='s1'", False, "a send's period changed", expect="keeps its period")
check(db23, "UPDATE ExecDigestSends SET Kind='Manual' WHERE Id='s1'", False, "a send's kind changed", expect="keeps its period")
check(db23, "UPDATE ExecDigestSends SET WorkspaceId='w2' WHERE Id='s1'", False, "a send moved to another workspace", expect="cannot move to another workspace")
check(db23, "UPDATE ExecDigestSends SET AttemptCount=1, LastError='boom', NextAttemptAt=? WHERE Id='s1'", True, "a failed build is retried later (still Pending)", (NOW,))
check(db23, "UPDATE ExecDigestSends SET Status='Queued', NextAttemptAt=NULL, FinishedAt=?, BodyHash=?, BodyText='t', BodyHtml='<p>h</p>', Subject='s', RecipientCount=3, ScopeWorkspaceIds='[\"default\"]' WHERE Id='s1'", True, "a built digest is Queued with its copy", (NOW, H23))
check(db23, "UPDATE ExecDigestSends SET BodyHtml='<p>other</p>' WHERE Id='s1'", False, "the stored copy changed", expect="does not change")
check(db23, "UPDATE ExecDigestSends SET BodyHash=? WHERE Id='s1'", False, "the stored hash changed", ('d' * 64,), expect="does not change")
check(db23, "UPDATE ExecDigestSends SET Status='Failed' WHERE Id='s1'", False, "a finished send changing state", expect="does not change state again")
check(db23, "UPDATE ExecDigestSends SET Status='Failed', NextAttemptAt=NULL, FinishedAt=?, LastError='gave up' WHERE Id='s3'", True, "a send given up on (Failed)", (NOW,))
check(db23, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,EntityType,EntityId,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo1','ceo@example.com','ExecDigest','S','T','<p>H</p>','ExecDigest','s1','execdigest:s1:r2','Pending',?,?)", True, "a digest copy in the email outbox (UPGRADE 023: the ExecDigest category)", (NOW, NOW))
check(db23, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,CreatedAt) VALUES('eo2','ceo@example.com','MonthlyDigest','S','T','<p>H</p>','Pending',?,?)", False, "a category outside the list is still refused", (NOW, NOW), expect="CHECK")
check(db23, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo3','ceo@example.com','ExecDigest','S','T','<p>H</p>','execdigest:s1:r2','Pending',?,?)", False, "the same digest copy queued twice (the outbox dedup key)", (NOW, NOW), expect="UNIQUE")
# <<< UPGRADE 023 <<<
# >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back. Own block so a merge with another session's tests is a paste. >>>
print("\nServiceNow write-back: settings, the change-request ledger and CAB approval as append-only evidence (D61/D64, REOS-169)")
db26 = db_fresh()
db26.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30','{NOW}','{NOW}','w2');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30','{NOW}','{NOW}'),('t3','R26.12','2026-12-15','{NOW}','{NOW}');
""")
M26 = 'c' * 32
H26, H26B = 'a' * 64, 'b' * 64
SC = ("INSERT INTO ServiceNowChanges(Id,WorkspaceId,ReleaseTrainId,ChangeType,ChangeModel,StandardTemplateId,Operation,ChangeNumber,SysId,CorrelationId,DesiredValue,DesiredHash,AppliedHash,Status,ApprovedByUserId,ApprovedAt,AppliedAt,ClosedAt,CreatedAt) "
      "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def sc(i, train='t1', ws='default', typ='normal', op='Create', num=None, sysid=None, status='Pending', by=None, at=None, applied=None, applied_at=None, closed=None, value='{"short_description":"R"}', h=H26, corr=None, tmpl=None):
    return (i, ws, train, typ, M26, tmpl, op, num, sysid, corr or f'releaseos:{i}-xxxx', value, h, applied, status, by, at, applied_at, closed, NOW)
check(db26, "INSERT INTO ServiceNowWritebackSettings(WorkspaceId) VALUES('default')", True, "a settings row defaults to write-back OFF with approval required and no change model")
assert_true(db26.execute("SELECT WriteEnabled, RequireApproval, ChangeType, ChangeModel FROM ServiceNowWritebackSettings").fetchone() == (0, 1, None, None), "the defaults: off, approval required, no change type, no change model")
check(db26, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1 WHERE WorkspaceId='default'", False, "write-back on without who and when", expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", False, "write-back on without an explicit change type and model", (NOW,), expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET ChangeType='major' WHERE WorkspaceId='default'", False, "a change type outside normal/standard/emergency", expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET ChangeModel='not-a-sys-id' WHERE WorkspaceId='default'", False, "a change model that is not a sys_id", expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', ChangeType='standard', ChangeModel=? WHERE WorkspaceId='default'", False, "standard changes need the template", (NOW, M26), expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET RequireApproval=2 WHERE WorkspaceId='default'", False, "approval flag outside 0/1", expect="CHECK")
check(db26, "UPDATE ServiceNowWritebackSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", False, "settings moved to another workspace", expect="cannot move to another workspace")
check(db26, SC, True, "a Create queued Pending", sc('s1'))
check(db26, SC, False, "a second change request for one release", sc('s2'), expect="UNIQUE")
check(db26, SC, False, "an Update for a change request that does not exist yet", sc('s3', train='t2', op='Update'), expect="CHECK")
check(db26, SC, False, "a number without a sys_id", sc('s3', train='t2', num='CHG0030001'), expect="CHECK")
check(db26, SC, False, "a change number that is not CHG...", sc('s3', train='t2', num='INC0030001', sysid=M26), expect="CHECK")
check(db26, SC, False, "a standard change without its template", sc('s3', train='t2', typ='standard'), expect="CHECK")
check(db26, SC, False, "a desired value that is not JSON", sc('s3', train='t2', value='{nope'), expect="CHECK")
check(db26, SC, False, "a hash that is not 64 hex", sc('s3', train='t2', h='zz'), expect="CHECK")
check(db26, SC, False, "Pending but already approved", sc('s3', train='t2', by='rte', at=NOW), expect="CHECK")
check(db26, SC, False, "Approved without an approval time", sc('s3', train='t2', status='Approved', by='rte'), expect="CHECK")
check(db26, SC, False, "Applied with another hash than the desired one", sc('s3', train='t2', status='Applied', by='rte', at=NOW, applied=H26B, applied_at=NOW, num='CHG0030001', sysid=M26), expect="CHECK")
check(db26, SC, False, "Applied without a change number", sc('s3', train='t2', status='Applied', by='rte', at=NOW, applied=H26, applied_at=NOW), expect="CHECK")
check(db26, SC, False, "closed without a Close", sc('s3', train='t2', op='Update', num='CHG0030001', sysid=M26, status='Applied', by='rte', at=NOW, applied=H26, applied_at=NOW, closed=NOW), expect="CHECK")
check(db26, SC, False, "a change request for a release of another workspace", sc('s3', train='tw2'), expect="belongs to another workspace")
check(db26, "UPDATE ServiceNowChanges SET ReleaseTrainId='t2' WHERE Id='s1'", False, "a change request moved to another release", expect="keeps its release, its number and its sys_id")
check(db26, "UPDATE ServiceNowChanges SET WorkspaceId='w2' WHERE Id='s1'", False, "a change request moved to another workspace", expect="cannot move to another workspace")
check(db26, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='s1'", True, "a person approves the Create", (NOW,))
check(db26, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ChangeNumber='CHG0030001', SysId=? WHERE Id='s1'", False, "applied while write-back is OFF", (NOW, M26), expect="switched off")
db26.execute("UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', ChangeType='normal', ChangeModel=? WHERE WorkspaceId='default'", (NOW, M26))
check(db26, SC, True, "a second release's Create queued Pending", sc('s4', train='t2'))
check(db26, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='s4'", False, "applied without ever being approved", (NOW,), expect="only after it was approved")
check(db26, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ChangeNumber='CHG0030001', SysId=? WHERE Id='s1'", True, "an approved Create applied once write-back is ON: ServiceNow's number is recorded", (NOW, M26))
check(db26, "UPDATE ServiceNowChanges SET ChangeNumber='CHG0030002' WHERE Id='s1'", False, "the change number rewritten", expect="keeps its release, its number and its sys_id")
check(db26, "UPDATE ServiceNowChanges SET SysId=? WHERE Id='s1'", False, "the sys_id rewritten", ('d' * 32,), expect="keeps its release, its number and its sys_id")
check(db26, "UPDATE ServiceNowChanges SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"short_description\":\"R2\"}' WHERE Id='s1'", True, "a later desired value is queued as an Update, Pending again (the applied hash stays)", (H26B,))
check(db26, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='s1'", False, "approved with no person while approval is required", (NOW,), expect="requires a person to approve")
check(db26, SC, False, "queued Approved without a person while approval is required", sc('s5', train='t3', status='Approved', at=NOW), expect="requires a person to approve")
db26.execute("UPDATE ServiceNowWritebackSettings SET RequireApproval=0 WHERE WorkspaceId='default'")
check(db26, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='s1'", True, "approved with no person once approval is switched off", (NOW,))
check(db26, "UPDATE ServiceNowChanges SET Operation='Close', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"state\":\"3\"}' WHERE Id='s1'", True, "the release completes: a Close is queued", ('e' * 64,))
check(db26, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId='rte' WHERE Id='s1'", True, "a person approves the Close", (NOW,))
check(db26, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ClosedAt=? WHERE Id='s1'", True, "the Close is applied", (NOW, NOW))
check(db26, "UPDATE ServiceNowChanges SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL WHERE Id='s1'", False, "a closed change request written again", expect="closed ServiceNow change request is not written again")
check(db26, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=? WHERE Id='s4'", True, "a write queued with no approval needed is approved by the system", (NOW,))
check(db26, "UPDATE ServiceNowChanges SET Status='Failed', LastError='ServiceNow answered with HTTP 400' WHERE Id='s4'", True, "a write ServiceNow refused for good")
CO = "INSERT INTO ServiceNowCabObservations(Id,WorkspaceId,ReleaseTrainId,StageGateId,ChangeNumber,Approval,RawApproval,ChangeState,EvidenceHash,ObservedAt) VALUES(?,?,?,?,?,?,?,?,?,?)"
check(db26, CO, True, "a CAB approval observed against the release", ('o1', 'default', 't1', None, 'CHG0030001', 'Approved', 'approved', 'Scheduled', H26, NOW))
check(db26, CO, True, "a CAB approval observed against a gate of that release", ('o2', 'default', 't1', 'g1', 'CHG0030001', 'Requested', 'requested', 'Authorize', H26B, NOW))
check(db26, CO, False, "an approval outside the four", ('o3', 'default', 't1', None, 'CHG0030001', 'Maybe', 'maybe', None, H26, NOW), expect="CHECK")
check(db26, CO, False, "a blank raw approval", ('o3', 'default', 't1', None, 'CHG0030001', 'Approved', '', None, H26, NOW), expect="CHECK")
check(db26, CO, False, "an evidence hash that is not 64 hex", ('o3', 'default', 't1', None, 'CHG0030001', 'Approved', 'approved', None, 'zz', NOW), expect="CHECK")
check(db26, CO, False, "a change number that is not CHG...", ('o3', 'default', 't1', None, 'X1', 'Approved', 'approved', None, H26, NOW), expect="CHECK")
check(db26, CO, False, "an observation for a release of another workspace", ('o3', 'default', 'tw2', None, 'CHG0030001', 'Approved', 'approved', None, H26, NOW), expect="belongs to another workspace")
check(db26, CO, False, "an observation against a gate of another release", ('o3', 'default', 't2', 'g1', 'CHG0030001', 'Approved', 'approved', None, H26, NOW), expect="gate belongs to another release")
check(db26, "UPDATE ServiceNowCabObservations SET Approval='Rejected' WHERE Id='o1'", False, "an observation edited (it is evidence)", expect="evidence and is never changed")
check(db26, "UPDATE ServiceNowCabObservations SET WorkspaceId='w2' WHERE Id='o1'", False, "an observation moved to another workspace (the evidence rule is written later, so it is the one reported)", expect="evidence and is never changed")
assert_true(db26.execute("SELECT Id, Status FROM StageGates WHERE ReleaseTrainId='t1' ORDER BY Id").fetchall() == [('g1', 'Pending'), ('g2', 'InProgress')], "an Approved CAB observation left every gate of the release as it was (an input, never a certification)")
check(db26, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al26','ServiceNow','RateLimited','fp26','ServiceNow is rate limiting write-back requests',?,?)", True, "a throttled ServiceNow write can be raised as an alert", (NOW, NOW))
# <<< UPGRADE 026 <<<

# >>> UPGRADE 024 (REOS-216): milestone slip tracking. Own block so a merge with another session's tests is a paste. >>>
print("\nMilestone dependencies: same workspace only, no cycles, identity fixed (REOS-216)")
db24 = db_fresh()
db24.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30','{NOW}','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30','{NOW}','{NOW}','w2');
INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn) VALUES('ma','t1','Code complete','2026-10-10'),('mb','t1','UAT sign-off','2026-10-20'),('mc','t2','Cert ready','2026-11-10'),('md','t1','Docs','2026-10-25'),('mx','tw2','EU milestone','2026-12-01');
""")
MD = "INSERT INTO MilestoneDependencies(Id,MilestoneId,DependsOnMilestoneId,CreatedByUserId,CreatedAt) VALUES(?,?,?,'rte',?)"
check(db24, MD, True, "a milestone depends on another of the same release", ('d1', 'mb', 'ma', NOW))
check(db24, MD, True, "a milestone depends on a milestone of another release (same workspace)", ('d2', 'mc', 'mb', NOW))
check(db24, MD, False, "the same dependency twice", ('d3', 'mb', 'ma', NOW), expect="UNIQUE")
check(db24, MD, False, "a milestone that depends on itself", ('d4', 'ma', 'ma', NOW), expect="cannot depend on itself")
check(db24, MD, False, "a two-milestone loop (A needs B, B needs A)", ('d5', 'ma', 'mb', NOW), expect="cannot depend on itself")
check(db24, MD, False, "a longer loop across releases (A needs C, C needs B, B needs A)", ('d6', 'ma', 'mc', NOW), expect="cannot depend on itself")
check(db24, MD, True, "a diamond is not a loop (D needs A, C needs D)", ('d7', 'md', 'ma', NOW))
check(db24, MD, True, "... and C needs D", ('d8', 'mc', 'md', NOW))
check(db24, MD, False, "a dependency on a milestone of another workspace", ('d9', 'ma', 'mx', NOW), expect="another workspace")
check(db24, MD, False, "a dependency from a milestone of another workspace", ('d10', 'mx', 'ma', NOW), expect="another workspace")
check(db24, MD, False, "a dependency on a milestone that does not exist", ('d11', 'ma', 'nope', NOW), expect="FOREIGN KEY")
check(db24, "UPDATE MilestoneDependencies SET DependsOnMilestoneId='md' WHERE Id='d1'", False, "a dependency pointed at another milestone", expect="keeps its two milestones")
check(db24, "UPDATE MilestoneDependencies SET MilestoneId='md' WHERE Id='d1'", False, "a dependency moved to another milestone", expect="keeps its two milestones")
check(db24, "DELETE FROM MilestoneDependencies WHERE Id='d8'", True, "a dependency is removed")
check(db24, MD, True, "after removing C needs D, D may need C", ('d12', 'md', 'mc', NOW))
check(db24, "DELETE FROM TrainMilestones WHERE Id='mb'", True, "a milestone is deleted")
assert_true(db24.execute("SELECT COUNT(*) FROM MilestoneDependencies WHERE MilestoneId='mb' OR DependsOnMilestoneId='mb'").fetchone()[0] == 0, "its dependencies went with it")
# <<< UPGRADE 024 <<<
# >>> UPGRADE 025 (REOS-217, D61): scheduled reports. Own block so a merge with another session's tests is a paste. >>>
print("\nScheduled reports: schedules, recipients and the send log with its stored copy (D61, REOS-217)")
db25 = db_fresh()
db25.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE','{NOW}');
""")
SR = "INSERT INTO ScheduledReports(Id,WorkspaceId,Name,ReportKey,Section,Format,FiltersJson,Frequency,WeekDay,DayOfMonth,RunOn,SendTime,ZoneId,Subject,OwnerUserId,Status,ActivatedAt,PausedAt,PauseReason,CompletedAt,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)"
def sr(i, name='Weekly gates', ws='default', key='gates', section=None, fmt='Html', filters='{}', freq='Weekly', wd=1, dom=None, runon=None, time='08:00', owner='rte', status='Draft', act=None, paused=None, reason=None, done=None):
    return (i, ws, name, key, section, fmt, filters, freq, wd, dom, runon, time, 'America/Chicago', 'Gate status', owner, status, act, paused, reason, done, 'rte', NOW)
RR = "INSERT INTO ScheduledReportRecipients(Id,WorkspaceId,ScheduleId,UserId,Address,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?)"
RS = "INSERT INTO ScheduledReportSends(Id,WorkspaceId,ScheduleId,PeriodKey,Kind,Status,OwnerUserId,ReportKey,Format,FiltersJson,CreatedAt,NextAttemptAt,FinishedAt,BodyHash,BodyText,BodyHtml,Subject,RecipientCount,RowCount,AttachmentName,AttachmentType,AttachmentBase64,AttachmentSha256,AttachmentSize) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)"
check(db25, SR, True, "a schedule is made as a draft (off)", sr('sc1'))
assert_true(db25.execute("SELECT Status, Format, Frequency, WeekDay, SendTime FROM ScheduledReports").fetchone() == ('Draft', 'Html', 'Weekly', 1, '08:00'), "the stored values are the ones given: a Draft, HTML, weekly, Monday 08:00")
check(db25, SR, False, "the same name twice in one workspace (any case)", sr('sc2', name='WEEKLY GATES'), expect="UNIQUE")
check(db25, SR, True, "the same name in another workspace", sr('sc2', ws='w2'))
check(db25, SR, False, "a weekly schedule without a day", sr('sc3', name='a', wd=None), expect="CHECK")
check(db25, SR, False, "a monthly schedule with a weekday and no day of the month", sr('sc3', name='a', freq='Monthly'), expect="CHECK")
check(db25, SR, False, "a day of the month above 28", sr('sc3', name='a', freq='Monthly', wd=None, dom=29), expect="CHECK")
check(db25, SR, True, "a monthly schedule", sr('sc3', name='Monthly gates', freq='Monthly', wd=None, dom=28))
check(db25, SR, False, "a one-off without its day", sr('sc4', name='b', freq='Once', wd=None), expect="CHECK")
check(db25, SR, False, "a one-off day that is not a date", sr('sc4', name='b', freq='Once', wd=None, runon='tomorrow'), expect="CHECK")
check(db25, SR, True, "a one-off", sr('sc4', name='One off', freq='Once', wd=None, runon='2026-12-24'))
check(db25, SR, False, "a format outside the three", sr('sc5', name='c', fmt='Xlsx'), expect="CHECK")
check(db25, SR, False, "a section on an HTML schedule (only a CSV has one)", sr('sc5', name='c', section='gates'), expect="CHECK")
check(db25, SR, True, "a CSV schedule names its table", sr('sc5', name='Gates CSV', fmt='Csv', section='gates'))
check(db25, SR, False, "a report key with capitals", sr('sc6', name='d', key='Gates'), expect="CHECK")
check(db25, SR, False, "filters that are not JSON", sr('sc6', name='d', filters='status=Gated'), expect="CHECK")
check(db25, SR, False, "a time of 24:00", sr('sc6', name='d', time='24:00'), expect="CHECK")
check(db25, SR, False, "a blank name", sr('sc6', name='   '), expect="CHECK")
check(db25, SR, False, "a status outside the four", sr('sc6', name='d', status='Retired'), expect="CHECK")
check(db25, SR, False, "Active without its switch-on time", sr('sc6', name='d', status='Active'))
check(db25, SR, False, "a switch-on time while a draft", sr('sc6', name='d', act=NOW), expect="CHECK")
check(db25, SR, False, "Paused without a reason", sr('sc6', name='d', status='Paused', paused=NOW), expect="CHECK")
check(db25, SR, False, "Completed without its time", sr('sc6', name='d', status='Completed'), expect="CHECK")
check(db25, SR, False, "an owner who is not a member of the workspace", sr('sc6', name='d', ws='w2', owner='rm'), expect="not a member of this workspace")
check(db25, SR, False, "switched on at creation with nobody to send to", sr('sc6', name='d', status='Active', act=NOW), expect="at least one recipient")
check(db25, SR, False, "a schedule in a workspace that does not exist", sr('sc6', name='d', ws='nowhere'))
check(db25, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=? WHERE Id='sc1'", False, "switched on with nobody to send to", (NOW,), expect="at least one recipient")
check(db25, RR, True, "an outside address is added", ('rc1', 'default', 'sc1', None, 'board@example.com', 'rte', NOW))
check(db25, RR, False, "the same address twice on one schedule (any case)", ('rc2', 'default', 'sc1', None, 'BOARD@example.com', 'rte', NOW), expect="UNIQUE")
check(db25, RR, False, "a recipient with both a person and an address", ('rc2', 'default', 'sc1', 'rm', 'x@example.com', 'rte', NOW), expect="CHECK")
check(db25, RR, False, "a recipient with neither", ('rc2', 'default', 'sc1', None, None, 'rte', NOW), expect="CHECK")
check(db25, RR, False, "an address with a space", ('rc2', 'default', 'sc1', None, 'a b@example.com', 'rte', NOW), expect="CHECK")
check(db25, RR, False, "a person who is not a member of the workspace", ('rc2', 'w2', 'sc2', 'rm', None, 'rte', NOW), expect="not a member of this workspace")
check(db25, RR, False, "a recipient of a schedule of another workspace", ('rc2', 'w2', 'sc1', 'rte', None, 'rte', NOW), expect="same workspace")
check(db25, RR, True, "a person is added", ('rc3', 'default', 'sc1', 'rm', None, 'rte', NOW))
check(db25, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=? WHERE Id='sc1'", True, "switched on once there is a recipient", (NOW,))
check(db25, "DELETE FROM ScheduledReportRecipients WHERE Id='rc1'", True, "a recipient is removed while another remains")
check(db25, "DELETE FROM ScheduledReportRecipients WHERE Id='rc3'", False, "the last recipient of a schedule that is on is removed", expect="last recipient")
check(db25, "UPDATE ScheduledReportRecipients SET UnsubscribedAt=? WHERE Id='rc3'", True, "a recipient unsubscribes", (NOW,))
check(db25, "DELETE FROM ScheduledReportRecipients WHERE Id='rc3'", True, "an unsubscribed recipient is removed (they are not counted)")
db25.execute(RR, ('rc4', 'default', 'sc1', None, 'ceo@example.com', 'rte', NOW))
check(db25, "UPDATE ScheduledReportRecipients SET Address='other@example.com' WHERE Id='rc4'", False, "a recipient's address changed", expect="keeps their schedule, person or address")
check(db25, "UPDATE ScheduledReportRecipients SET ScheduleId='sc3' WHERE Id='rc4'", False, "a recipient moved to another schedule", expect="keeps their schedule, person or address")
check(db25, "UPDATE ScheduledReportRecipients SET WorkspaceId='w2' WHERE Id='rc4'", False, "a recipient moved to another workspace", expect="cannot move to another workspace")
check(db25, "UPDATE ScheduledReports SET ReportKey='portfolio' WHERE Id='sc1'", False, "a schedule's report changed", expect="keeps its report")
check(db25, "UPDATE ScheduledReports SET WorkspaceId='w2' WHERE Id='sc1'", False, "a schedule moved to another workspace", expect="cannot move to another workspace")
check(db25, "UPDATE ScheduledReports SET OwnerUserId='rm' WHERE Id='sc2'", False, "an owner who is not a member of the workspace", expect="not a member of this workspace")
check(db25, "UPDATE ScheduledReports SET Format='Pdf', SendTime='09:30', Version=2 WHERE Id='sc1'", True, "the format and time are edited")
check(db25, "UPDATE ScheduledReports SET Status='Paused', ActivatedAt=NULL, PausedAt=?, PauseReason='The owner left the workspace' WHERE Id='sc1'", True, "a schedule is paused with its reason", (NOW,))
check(db25, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=?, PausedAt=NULL, PauseReason=NULL WHERE Id='sc1'", True, "and resumed (it has a recipient)", (NOW,))
check(db25, "UPDATE ScheduledReports SET Status='Completed', ActivatedAt=NULL, CompletedAt=? WHERE Id='sc1'", True, "a schedule is completed", (NOW,))
check(db25, "UPDATE ScheduledReports SET Status='Paused', CompletedAt=NULL, PausedAt=?, PauseReason='again' WHERE Id='sc1'", False, "a completed schedule changing state", (NOW,), expect="does not change state again")
H25 = 'c' * 64
def PEND(i, key, kind='Schedule', sched='sc3', ws='default'): return (i, ws, sched, key, kind, 'Pending', 'rte', 'gates', 'Html', '{}', NOW, NOW, None, None, None, None, None, None, None, None, None, None, None, None)
check(db25, RS, True, "a scheduled send claimed (Pending, with a lease time)", PEND('x1', 'schedule:2026-12-28T14:00:00Z'))
check(db25, RS, False, "the same period claimed twice for one schedule (the exactly-once claim)", PEND('x2', 'schedule:2026-12-28T14:00:00Z'), expect="UNIQUE")
check(db25, RS, True, "the same period for another schedule", PEND('x3', 'schedule:2026-12-28T14:00:00Z', sched='sc4'))
check(db25, RS, False, "a send of a schedule in another workspace", PEND('x4', 'manual:x4', 'Manual', sched='sc3', ws='w2'), expect="same workspace")
check(db25, RS, False, "a kind outside the three", PEND('x4', 'weird:2026-12-28T14:00:00Z', 'Other'), expect="CHECK")
check(db25, RS, False, "Pending with no lease time", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Pending', 'rte', 'gates', 'Html', '{}', NOW, None, None, None, None, None, None, None, None, None, None, None, None, None), expect="CHECK")
check(db25, RS, False, "Queued without its stored copy", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Queued', 'rte', 'gates', 'Html', '{}', NOW, None, NOW, None, None, None, None, 3, 10, None, None, None, None, None), expect="CHECK")
check(db25, RS, False, "an attachment name without its file", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Queued', 'rte', 'gates', 'Pdf', '{}', NOW, None, NOW, H25, 't', 'h', 's', 3, 10, 'gates.pdf', None, None, None, None), expect="CHECK")
check(db25, RS, False, "an attachment hash that is not 64 hex", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Queued', 'rte', 'gates', 'Pdf', '{}', NOW, None, NOW, H25, 't', 'h', 's', 3, 10, 'gates.pdf', 'application/pdf', 'JVBERg==', 'zz', 5), expect="CHECK")
check(db25, RS, False, "an attachment above 10 MB", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Queued', 'rte', 'gates', 'Pdf', '{}', NOW, None, NOW, H25, 't', 'h', 's', 3, 10, 'gates.pdf', 'application/pdf', 'JVBERg==', H25, 10485761), expect="CHECK")
check(db25, RS, False, "filters that are not JSON", ('x4', 'default', 'sc3', 'manual:x4', 'Manual', 'Pending', 'rte', 'gates', 'Html', 'x', NOW, NOW, None, None, None, None, None, None, None, None, None, None, None, None), expect="CHECK")
check(db25, "UPDATE ScheduledReportSends SET PeriodKey='schedule:2026-12-29T14:00:00Z' WHERE Id='x1'", False, "a send's period changed", expect="keeps its schedule")
check(db25, "UPDATE ScheduledReportSends SET Kind='Manual' WHERE Id='x1'", False, "a send's kind changed", expect="keeps its schedule")
check(db25, "UPDATE ScheduledReportSends SET ScheduleId='sc4' WHERE Id='x1'", False, "a send moved to another schedule", expect="keeps its schedule")
check(db25, "UPDATE ScheduledReportSends SET OwnerUserId='rm' WHERE Id='x1'", False, "a send's owner changed", expect="keeps its schedule")
check(db25, "UPDATE ScheduledReportSends SET WorkspaceId='w2' WHERE Id='x1'", False, "a send moved to another workspace", expect="cannot move to another workspace")
check(db25, "UPDATE ScheduledReportSends SET AttemptCount=1, LastError='boom', NextAttemptAt=? WHERE Id='x1'", True, "a failed build is retried later (still Pending)", (NOW,))
check(db25, "UPDATE ScheduledReportSends SET Status='Queued', NextAttemptAt=NULL, FinishedAt=?, BodyHash=?, BodyText='t', BodyHtml='<p>h</p>', Subject='s', RecipientCount=3, RowCount=12, Format='Html' WHERE Id='x1'", True, "a built report is Queued with its copy", (NOW, H25))
check(db25, "UPDATE ScheduledReportSends SET BodyHtml='<p>other</p>' WHERE Id='x1'", False, "the stored copy changed", expect="does not change")
check(db25, "UPDATE ScheduledReportSends SET BodyHash=? WHERE Id='x1'", False, "the stored hash changed", ('d' * 64,), expect="does not change")
check(db25, "UPDATE ScheduledReportSends SET AttachmentName='x.pdf', AttachmentType='application/pdf', AttachmentBase64='JVBERg==', AttachmentSha256=?, AttachmentSize=5 WHERE Id='x1'", False, "an attachment added to a stored copy", (H25,), expect="does not change")
check(db25, "UPDATE ScheduledReportSends SET Status='Failed' WHERE Id='x1'", False, "a finished send changing state", expect="does not change state again")
check(db25, RS, True, "a PDF copy with its attachment", ('x5', 'default', 'sc3', 'manual:x5', 'Manual', 'Queued', 'rte', 'gates', 'Pdf', '{}', NOW, None, NOW, H25, 't', 'h', 's', 3, 10, 'gates.pdf', 'application/pdf', 'JVBERg==', H25, 5))
check(db25, RS, True, "a send with nothing to report", ('x6', 'default', 'sc3', 'manual:x6', 'Manual', 'NoData', 'rte', 'gates', 'Html', '{}', NOW, None, NOW, None, None, None, None, 0, 0, None, None, None, None, None))
check(db25, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,EntityType,EntityId,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo1','ceo@example.com','ScheduledReport','S','T','<p>H</p>','ScheduledReportSend','x5','schedrep:x5:rc4','Pending',?,?)", True, "a scheduled report copy in the email outbox (UPGRADE 025: the ScheduledReport category)", (NOW, NOW))
check(db25, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo2','ceo@example.com','ScheduledReport','S','T','<p>H</p>','schedrep:x5:rc4','Pending',?,?)", False, "the same copy queued twice (the outbox dedup key)", (NOW, NOW), expect="UNIQUE")
check(db25, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,CreatedAt) VALUES('eo3','ceo@example.com','Weekly','S','T','<p>H</p>','Pending',?,?)", False, "a category outside the list is still refused", (NOW, NOW), expect="CHECK")
# <<< UPGRADE 025 <<<
# >>> UPGRADE 027 (REOS-170, D61): GitHub App (read-only). Own block so a merge with another session's tests is a paste. >>>
print("\nGitHub App: installations, linked repositories, merged pull requests, tags and release manifests (D61, REOS-170)")
db27 = db_fresh()
db27.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
""")
SHA1, SHA2, SHA3 = 'a' * 40, 'b' * 40, 'c' * 40
GI = "INSERT INTO GitHubInstallations(Id,WorkspaceId,InstallationId,AppId,AccountLogin,Status,GrantedPermissions,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,'rte',?)"
RO = '{"metadata":"read","pull_requests":"read","contents":"read"}'
check(db27, GI, True, "a read-only installation", ('gi1', 'default', 1001, 55, 'acme', 'Active', RO, NOW))
check(db27, GI, True, "the same installation id in another workspace", ('gi2', 'w2', 1001, 55, 'acme', 'Active', RO, NOW))
check(db27, GI, False, "the same installation id twice in a workspace", ('gi3', 'default', 1001, 55, 'acme', 'Active', RO, NOW), expect="UNIQUE")
check(db27, GI, False, "an installation with a write permission", ('gi3', 'default', 1002, 55, 'acme', 'Active', '{"contents":"write"}', NOW), expect="read-only")
check(db27, GI, False, "an installation with an admin permission", ('gi3', 'default', 1002, 55, 'acme', 'Active', '{"organization_administration":"admin"}', NOW), expect="read-only")
check(db27, GI, False, "permissions that are not a JSON object", ('gi3', 'default', 1002, 55, 'acme', 'Active', '[1]', NOW), expect="CHECK")
check(db27, GI, False, "a status outside Active/Suspended/Removed", ('gi3', 'default', 1002, 55, 'acme', 'Gone', RO, NOW), expect="CHECK")
check(db27, GI, False, "an account login with a space", ('gi3', 'default', 1002, 55, 'ac me', 'Active', RO, NOW), expect="CHECK")
check(db27, "UPDATE GitHubInstallations SET GrantedPermissions='{\"pull_requests\":\"write\"}' WHERE Id='gi1'", False, "an installation widened to write later", expect="read-only")
check(db27, "UPDATE GitHubInstallations SET GrantedPermissions='{\"pull_requests\":\"read\"}', Version=2 WHERE Id='gi1'", True, "an installation narrowed to read")
check(db27, "UPDATE GitHubInstallations SET WorkspaceId='w2' WHERE Id='gi1'", False, "an installation moved to another workspace", expect="cannot move to another workspace")
GR = "INSERT INTO GitHubRepositories(Id,WorkspaceId,InstallationRowId,FullName,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,'rte',?)"
check(db27, GR, True, "a repository", ('gr1', 'default', 'gi1', 'acme/shop', NOW))
check(db27, GR, False, "the same repository twice in a workspace", ('gr2', 'default', 'gi1', 'acme/shop', NOW), expect="UNIQUE")
check(db27, GR, False, "a repository name with upper case", ('gr2', 'default', 'gi1', 'Acme/Shop', NOW), expect="CHECK")
check(db27, GR, False, "a repository name without an owner", ('gr2', 'default', 'gi1', 'shop', NOW), expect="CHECK")
check(db27, GR, False, "a repository name with three parts", ('gr2', 'default', 'gi1', 'a/b/c', NOW), expect="CHECK")
check(db27, GR, False, "a repository of an installation in another workspace", ('gr2', 'w2', 'gi1', 'acme/other', NOW), expect="belongs to another workspace")
check(db27, "UPDATE GitHubRepositories SET InstallationRowId='gi2' WHERE Id='gr1'", False, "a repository moved to another installation", expect="cannot move to another workspace")
GP = "INSERT INTO GitHubPullRequests(Id,WorkspaceId,RepositoryId,Number,Title,AuthorLogin,BaseRef,MergedAt,MergeCommitSha,Source,FirstSeenAt,LastSeenAt) VALUES(?,?,?,?,?,'dev1','main',?,?,?,?,?)"
check(db27, GP, True, "a merged pull request", ('pr1', 'default', 'gr1', 11, 'Add cart', NOW, SHA1, 'Webhook', NOW, NOW))
check(db27, GP, False, "the same pull request number twice (a replay is an upsert)", ('pr2', 'default', 'gr1', 11, 'Add cart', NOW, SHA1, 'Sync', NOW, NOW), expect="UNIQUE")
check(db27, GP, False, "a merge commit that is not a hash", ('pr2', 'default', 'gr1', 12, 'Fix', NOW, 'XYZ', 'Sync', NOW, NOW), expect="CHECK")
check(db27, GP, False, "a number of zero", ('pr2', 'default', 'gr1', 0, 'Fix', NOW, SHA2, 'Sync', NOW, NOW), expect="CHECK")
check(db27, GP, False, "an empty title", ('pr2', 'default', 'gr1', 12, '', NOW, SHA2, 'Sync', NOW, NOW), expect="CHECK")
check(db27, GP, False, "a source outside Webhook/Sync", ('pr2', 'default', 'gr1', 12, 'Fix', NOW, SHA2, 'Manual', NOW, NOW), expect="CHECK")
check(db27, GP, False, "a pull request of a repository in another workspace", ('pr2', 'w2', 'gr1', 12, 'Fix', NOW, SHA2, 'Sync', NOW, NOW), expect="belongs to another workspace")
check(db27, "UPDATE GitHubPullRequests SET Number=99 WHERE Id='pr1'", False, "a merged pull request renumbered", expect="does not change")
check(db27, "UPDATE GitHubPullRequests SET MergeCommitSha=? WHERE Id='pr1'", False, "a merge commit rewritten", (SHA2,), expect="does not change")
check(db27, "UPDATE GitHubPullRequests SET Title='Add shopping cart', LastSeenAt=? WHERE Id='pr1'", True, "a title edited on GitHub is followed", (NOW,))
check(db27, "UPDATE GitHubPullRequests SET WorkspaceId='w2' WHERE Id='pr1'", False, "a merged pull request moved to another workspace", expect="cannot move to another workspace")
GT = "INSERT INTO GitHubTags(Id,WorkspaceId,RepositoryId,Name,CommitSha,CommitAt,FirstSeenAt,LastSeenAt) VALUES(?,?,?,?,?,?,?,?)"
check(db27, GT, True, "a tag", ('tg1', 'default', 'gr1', 'v1.0.0', SHA1, NOW, NOW, NOW))
check(db27, GT, False, "the same tag twice", ('tg2', 'default', 'gr1', 'v1.0.0', SHA2, NOW, NOW, NOW), expect="UNIQUE")
check(db27, GT, False, "a tag name with a space", ('tg2', 'default', 'gr1', 'v 1', SHA2, NOW, NOW, NOW), expect="CHECK")
check(db27, GT, False, "a tag of a repository in another workspace", ('tg2', 'w2', 'gr1', 'v2.0.0', SHA2, NOW, NOW, NOW), expect="belongs to another workspace")
check(db27, GT, True, "a second tag", ('tg3', 'default', 'gr1', 'v1.1.0', SHA3, NOW, NOW, NOW))
check(db27, "UPDATE GitHubTags SET ReleaseName='Shop 1.1', ReleasePublishedAt=? WHERE Id='tg3'", True, "a release published on a tag", (NOW,))
check(db27, "UPDATE GitHubTags SET WorkspaceId='w2' WHERE Id='tg3'", False, "a tag moved to another workspace", expect="cannot move to another workspace")
GM = "INSERT INTO GitHubManifests(Id,WorkspaceId,ReleaseTrainId,RepositoryId,FromTag,ToTag,FromSha,ToSha,CommitCount,PullRequestCount,BuiltByUserId,BuiltAt) VALUES(?,?,?,?,?,?,?,?,?,?,'rte',?)"
check(db27, GM, True, "a manifest between two tags, linked to a release", ('gm1', 'default', 't1', 'gr1', 'v1.0.0', 'v1.1.0', SHA1, SHA3, 4, 1, NOW))
check(db27, GM, True, "a rebuild is a new manifest", ('gm2', 'default', 't1', 'gr1', 'v1.0.0', 'v1.1.0', SHA1, SHA3, 4, 1, NOW))
check(db27, GM, False, "a manifest from a tag to itself", ('gm3', 'default', 't1', 'gr1', 'v1.0.0', 'v1.0.0', SHA1, SHA1, 0, 0, NOW), expect="CHECK")
check(db27, GM, False, "a manifest of a repository in another workspace", ('gm3', 'w2', 't1', 'gr1', 'v1.0.0', 'v1.1.0', SHA1, SHA3, 0, 0, NOW), expect="belongs to another workspace")
db27.execute("INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t-eu','EU1','2026-10-30',?,?,'w2')", (NOW, NOW))
check(db27, GM, False, "a manifest linked to a release in another workspace", ('gm3', 'default', 't-eu', 'gr1', 'v1.0.0', 'v1.1.0', SHA1, SHA3, 0, 0, NOW), expect="belongs to another workspace")
check(db27, "UPDATE GitHubManifests SET PullRequestCount=9 WHERE Id='gm1'", False, "a manifest edited", expect="snapshot")
check(db27, "DELETE FROM GitHubManifests WHERE Id='gm2'", False, "a manifest deleted", expect="never deleted")
GMI = "INSERT INTO GitHubManifestItems(Id,ManifestId,WorkspaceId,Number,Title,AuthorLogin,MergedAt,MergeCommitSha) VALUES(?,?,?,?,?,'dev1',?,?)"
check(db27, GMI, True, "a pull request in a manifest", ('mi1', 'gm1', 'default', 11, 'Add cart', NOW, SHA2))
check(db27, GMI, False, "the same pull request twice in a manifest", ('mi2', 'gm1', 'default', 11, 'Add cart', NOW, SHA2), expect="UNIQUE")
check(db27, GMI, False, "an item of a manifest in another workspace", ('mi2', 'gm1', 'w2', 12, 'x', NOW, SHA2), expect="belongs to another workspace")
check(db27, "UPDATE GitHubManifestItems SET Title='Other' WHERE Id='mi1'", False, "a manifest item edited", expect="snapshot")
check(db27, "DELETE FROM GitHubManifestItems WHERE Id='mi1'", False, "a manifest item deleted", expect="never deleted")
check(db27, "UPDATE GitHubManifestItems SET ManifestId='gm2' WHERE Id='mi1'", False, "a manifest item moved to another manifest", expect="snapshot")
# <<< UPGRADE 027 <<<

# >>> UPGRADE 028 (REOS-199): tenants. A tenant never crosses: every root row carries its workspace's tenant and keeps it; workspaces and people never change tenant >>>
SECTION = "Tenants: the tenant above workspaces, and a tenant never crosses (REOS-199, D45)"
print(SECTION)
TN_INSERT = "must belong to the tenant of its workspace"
TN_MOVE = "cannot move to another tenant"
dn = db_fresh()
check(dn, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", True, "a second tenant", (NOW,))
check(dn, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','Acme again','acme',?)", False, "a tenant slug twice", (NOW,), expect="UNIQUE")
check(dn, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','X','not a slug',?)", False, "a tenant slug with spaces", (NOW,), expect="CHECK")
check(dn, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','  ','t3',?)", False, "a blank tenant name", (NOW,), expect="CHECK")
check(dn, "INSERT INTO Tenants(Id,Name,Slug,Status,CreatedAt) VALUES('t3','X','t3','Gone',?)", False, "a tenant status outside Active and Suspended", (NOW,), expect="CHECK")
assert_true(dn.execute("SELECT Id, Name, Slug, Status FROM Tenants WHERE Id='default'").fetchone() == ('default', 'Default', 'default', 'Active'), "the default tenant exists in a new database")
assert_true(dn.execute("SELECT TenantId FROM Workspaces WHERE Id='default'").fetchone() == ('default',), "the default workspace is in the default tenant")
assert_true(dn.execute("SELECT TenantId FROM ReleaseTrains WHERE Id='t1'").fetchone() == ('default',), "a root row written without a tenant lands in the default one")
check(dn, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", True, "a workspace inside the second tenant", (NOW,))
check(dn, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wx','X','wx',?,'nobody')", False, "a workspace of a tenant that does not exist", (NOW,), expect="FOREIGN KEY")
check(dn, "UPDATE Workspaces SET TenantId='acme' WHERE Id='default'", False, "a workspace moved to another tenant", expect="A workspace " + TN_MOVE)
check(dn, "UPDATE Users SET TenantId='acme' WHERE Id='rte'", False, "a person moved to another tenant", expect="A person " + TN_MOVE)
check(dn, "UPDATE Tenants SET Name='Acme Inc' WHERE Id='acme'", True, "a tenant renamed")
check(dn, "UPDATE Tenants SET Id='acme2' WHERE Id='acme'", False, "a tenant id changed", expect="never changes")
check(dn, "DELETE FROM Tenants WHERE Id='default'", False, "the default tenant deleted", expect="default tenant cannot be deleted")
check(dn, "DELETE FROM Tenants WHERE Id='acme'", False, "a tenant that holds workspaces deleted", expect="FOREIGN KEY")
check(dn, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('tw','ops','Ops','wt','acme')", True, "a team of the tenant's own workspace, stamped with the tenant")
check(dn, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tx','ops2','Ops','wt')", False, "a row of Acme's workspace left in the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('ty','ops3','Ops','default','acme')", False, "a row of the default workspace stamped with Acme", expect=TN_INSERT)
check(dn, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('tz','ops4','Ops','wt','nobody')", False, "a row stamped with a tenant that does not exist is refused by the tenant rule first", expect=TN_INSERT)
check(dn, "UPDATE Teams SET TenantId='default' WHERE Id='tw'", False, "a row moved to the default tenant", expect=TN_MOVE)
check(dn, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wt','rte','RTE',?,'acme')", False, "a person of the default tenant added to Acme's workspace", (NOW,), expect="own tenant")
check(dn, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('wt','rte','RTE',?)", False, "the same person added with the default tenant", (NOW,), expect=TN_INSERT)
dn.execute("INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme')")
check(dn, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wt','ua','RTE',?,'acme')", True, "a person of Acme added to Acme's workspace", (NOW,))
check(dn, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('default','ua','RTE',?)", False, "a person of Acme added to a default-tenant workspace", (NOW,), expect="own tenant")
check(dn, "UPDATE WorkspaceMembers SET UserId='ua' WHERE WorkspaceId='default' AND UserId='dev'", False, "a membership handed to a person of another tenant", expect="own tenant")
# every root table: the insert rule, and (unless an append-only rule already refuses every update) the move rule
def tn_roots(db):
    names = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'").fetchall()]
    # UPGRADE 029's tables are the tenant's own (TenantId, no WorkspaceId): they are not roots of a workspace
    return sorted(t for t in names if t not in ('Users', 'Workspaces', 'Tenants') and {'TenantId', 'WorkspaceId'} <= {c[1] for c in db.execute(f"PRAGMA table_info({t})").fetchall()})
ROOTS_028 = tn_roots(dn)
assert_true(len(ROOTS_028) == 75 and 'AuditEvents' in ROOTS_028 and 'WorkspaceMembers' in ROOTS_028 and 'ReleaseTrains' in ROOTS_028 and 'SecretAccessLog' in ROOTS_028, "TenantId on every table that has WorkspaceId (75), on Users and on Workspaces, and on TenantKeys (REOS-202, no workspace), and nowhere else", str(len(ROOTS_028)))
APPEND_ONLY_028 = ['AiCreditPacks', 'GitHubManifestItems', 'GitHubManifests', 'SecretAccessLog', 'ServiceNowCabObservations']
no_update_rule = [t for t in ROOTS_028 if not dn.execute(f"SELECT 1 FROM sqlite_master WHERE type='trigger' AND name='trg_Tn_{t}_Update'").fetchone()]
assert_true(no_update_rule == APPEND_ONLY_028, "every root table but the five whose own rule refuses every update has the tenant move rule", str(no_update_rule))
# one case per table, written out (the parity runner attributes a refusal to the trigger by case, so a loop would prove only its first table)
check(dn, "INSERT INTO AiActions(WorkspaceId,TenantId) VALUES('wt','default')", False, "AiActions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO AiAllowancePeriods(WorkspaceId,TenantId) VALUES('wt','default')", False, "AiAllowancePeriods: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO AiCreditPacks(WorkspaceId,TenantId) VALUES('wt','default')", False, "AiCreditPacks: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO AiUsageLedger(WorkspaceId,TenantId) VALUES('wt','default')", False, "AiUsageLedger: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO AiWorkspaceSettings(WorkspaceId,TenantId) VALUES('wt','default')", False, "AiWorkspaceSettings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ApiTokens(WorkspaceId,TenantId) VALUES('wt','default')", False, "ApiTokens: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ApprovalPolicies(WorkspaceId,TenantId) VALUES('wt','default')", False, "ApprovalPolicies: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Approvals(WorkspaceId,TenantId) VALUES('wt','default')", False, "Approvals: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO AuditEvents(WorkspaceId,TenantId) VALUES('wt','default')", False, "AuditEvents: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO CabMeetingSeries(WorkspaceId,TenantId) VALUES('wt','default')", False, "CabMeetingSeries: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO CabMeetings(WorkspaceId,TenantId) VALUES('wt','default')", False, "CabMeetings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO CatalogServices(WorkspaceId,TenantId) VALUES('wt','default')", False, "CatalogServices: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ChangeRequests(WorkspaceId,TenantId) VALUES('wt','default')", False, "ChangeRequests: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Clients(WorkspaceId,TenantId) VALUES('wt','default')", False, "Clients: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO CommTemplateLibrary(WorkspaceId,TenantId) VALUES('wt','default')", False, "CommTemplateLibrary: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ConnectorState(WorkspaceId,TenantId) VALUES('wt','default')", False, "ConnectorState: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO DeploymentControlActions(WorkspaceId,TenantId) VALUES('wt','default')", False, "DeploymentControlActions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Deployments(WorkspaceId,TenantId) VALUES('wt','default')", False, "Deployments: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO EmailOutbox(WorkspaceId,TenantId) VALUES('wt','default')", False, "EmailOutbox: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO EmailSuppressions(WorkspaceId,TenantId) VALUES('wt','default')", False, "EmailSuppressions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Environments(WorkspaceId,TenantId) VALUES('wt','default')", False, "Environments: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ExecDigestRecipients(WorkspaceId,TenantId) VALUES('wt','default')", False, "ExecDigestRecipients: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ExecDigestSends(WorkspaceId,TenantId) VALUES('wt','default')", False, "ExecDigestSends: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ExecDigestSettings(WorkspaceId,TenantId) VALUES('wt','default')", False, "ExecDigestSettings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ExportJobs(WorkspaceId,TenantId) VALUES('wt','default')", False, "ExportJobs: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO FreezeWindows(WorkspaceId,TenantId) VALUES('wt','default')", False, "FreezeWindows: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubInstallations(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubInstallations: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubManifestItems(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubManifestItems: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubManifests(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubManifests: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubPullRequests(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubPullRequests: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubRepositories(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubRepositories: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubTags(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubTags: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Holidays(WorkspaceId,TenantId) VALUES('wt','default')", False, "Holidays: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO IcsTokens(WorkspaceId,TenantId) VALUES('wt','default')", False, "IcsTokens: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO IdempotencyKeys(WorkspaceId,TenantId) VALUES('wt','default')", False, "IdempotencyKeys: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ImportJobs(WorkspaceId,TenantId) VALUES('wt','default')", False, "ImportJobs: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO InboundWebhookDeliveries(WorkspaceId,TenantId) VALUES('wt','default')", False, "InboundWebhookDeliveries: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO InboundWebhookEndpoints(WorkspaceId,TenantId) VALUES('wt','default')", False, "InboundWebhookEndpoints: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO IngestKeys(WorkspaceId,TenantId) VALUES('wt','default')", False, "IngestKeys: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO JiraWritebackSettings(WorkspaceId,TenantId) VALUES('wt','default')", False, "JiraWritebackSettings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO JiraWritebacks(WorkspaceId,TenantId) VALUES('wt','default')", False, "JiraWritebacks: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO MetricRollups(WorkspaceId,TenantId) VALUES('wt','default')", False, "MetricRollups: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO MetricSamples(WorkspaceId,TenantId) VALUES('wt','default')", False, "MetricSamples: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Microsoft365Items(WorkspaceId,TenantId) VALUES('wt','default')", False, "Microsoft365Items: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Microsoft365Settings(WorkspaceId,TenantId) VALUES('wt','default')", False, "Microsoft365Settings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO NotificationPreferences(WorkspaceId,TenantId) VALUES('wt','default')", False, "NotificationPreferences: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Notifications(WorkspaceId,TenantId) VALUES('wt','default')", False, "Notifications: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ReleaseClientDates(WorkspaceId,TenantId) VALUES('wt','default')", False, "ReleaseClientDates: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ReleaseTrains(WorkspaceId,TenantId) VALUES('wt','default')", False, "ReleaseTrains: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ReleaseTypes(WorkspaceId,TenantId) VALUES('wt','default')", False, "ReleaseTypes: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ReleaseVersions(WorkspaceId,TenantId) VALUES('wt','default')", False, "ReleaseVersions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ScheduledReportRecipients(WorkspaceId,TenantId) VALUES('wt','default')", False, "ScheduledReportRecipients: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ScheduledReportSends(WorkspaceId,TenantId) VALUES('wt','default')", False, "ScheduledReportSends: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ScheduledReports(WorkspaceId,TenantId) VALUES('wt','default')", False, "ScheduledReports: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ServiceNowCabObservations(WorkspaceId,TenantId) VALUES('wt','default')", False, "ServiceNowCabObservations: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ServiceNowChanges(WorkspaceId,TenantId) VALUES('wt','default')", False, "ServiceNowChanges: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ServiceNowWritebackSettings(WorkspaceId,TenantId) VALUES('wt','default')", False, "ServiceNowWritebackSettings: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO SlackConnections(WorkspaceId,TenantId) VALUES('wt','default')", False, "SlackConnections: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO SlackEvents(WorkspaceId,TenantId) VALUES('wt','default')", False, "SlackEvents: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO SlackMessages(WorkspaceId,TenantId) VALUES('wt','default')", False, "SlackMessages: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO SlackUserLinks(WorkspaceId,TenantId) VALUES('wt','default')", False, "SlackUserLinks: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubProtectionApps(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubProtectionApps: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubProtectionRules(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubProtectionRules: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO GitHubProtectionDecisions(WorkspaceId,TenantId) VALUES('wt','default')", False, "GitHubProtectionDecisions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO SyncAlerts(WorkspaceId,TenantId) VALUES('wt','default')", False, "SyncAlerts: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO Teams(WorkspaceId,TenantId) VALUES('wt','default')", False, "Teams: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO ThresholdBreaches(WorkspaceId,TenantId) VALUES('wt','default')", False, "ThresholdBreaches: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO TrainTemplates(WorkspaceId,TenantId) VALUES('wt','default')", False, "TrainTemplates: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WebhookDeliveries(WorkspaceId,TenantId) VALUES('wt','default')", False, "WebhookDeliveries: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WebhookDeliveryAttempts(WorkspaceId,TenantId) VALUES('wt','default')", False, "WebhookDeliveryAttempts: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WebhookDestinations(WorkspaceId,TenantId) VALUES('wt','default')", False, "WebhookDestinations: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WebhookSubscriptions(WorkspaceId,TenantId) VALUES('wt','default')", False, "WebhookSubscriptions: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WorkspaceMembers(WorkspaceId,TenantId) VALUES('wt','default')", False, "WorkspaceMembers: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
check(dn, "INSERT INTO WorkspaceModules(WorkspaceId,TenantId) VALUES('wt','default')", False, "WorkspaceModules: a row of Acme's workspace stamped with the default tenant", expect=TN_INSERT)
# the move rule needs a row in each table: a scratch database with every other rule removed, rows filled in by column type
ds = db_fresh()
ds.execute("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", (NOW,))
ds.execute("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", (NOW,))
def tenant_rules_only(db):
    if DIALECT.name == "sqlite":
        for (n,) in db.execute("SELECT name FROM sqlite_master WHERE type='trigger' AND name NOT LIKE 'trg_Tn_%'").fetchall():
            db.execute(f"DROP TRIGGER {n}")
        db.commit()   # a PRAGMA foreign_keys inside a transaction does nothing
        db.execute("PRAGMA ignore_check_constraints=ON")
        db.execute("PRAGMA foreign_keys=OFF")
    else:
        cur = db.conn.cursor()
        cur.execute("SELECT c.relname, tg.tgname FROM pg_trigger tg JOIN pg_class c ON c.oid = tg.tgrelid WHERE NOT tg.tgisinternal "
                    "AND c.relnamespace = current_schema()::regnamespace AND tg.tgname !~ '^t[0-9]+_trg_Tn_'")
        for rel, tg in cur.fetchall():
            db.conn.cursor().execute(f'DROP TRIGGER "{tg}" ON "{rel}"')
        cur.execute("SELECT c.relname, k.conname FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid WHERE c.relnamespace = current_schema()::regnamespace AND k.contype IN ('c','f')")
        for rel, con in cur.fetchall():
            db.conn.cursor().execute(f'ALTER TABLE "{rel}" DROP CONSTRAINT "{con}"')
def filler_insert(db, t):
    cols = []
    if DIALECT.name == "sqlite":
        for cid, n, ty, nn, dflt, pk in db.execute(f"PRAGMA table_info({t})").fetchall():
            if n not in ('WorkspaceId', 'TenantId') and nn and dflt is None and not (pk and ty.upper() == 'INTEGER'):
                cols.append((n, "0" if ty.upper() in ('INTEGER', 'REAL') else "'x'"))
    else:
        cur = db.conn.cursor()
        cur.execute("SELECT column_name, data_type FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = %s "
                    "AND is_nullable = 'NO' AND column_default IS NULL AND is_identity = 'NO' AND is_generated = 'NEVER'", (t,))
        for n, ty in cur.fetchall():
            if n not in ('WorkspaceId', 'TenantId'):
                cols.append((n, "0" if ty in ('bigint', 'integer', 'smallint', 'double precision', 'real') else "'x'"))
    names = ['WorkspaceId', 'TenantId'] + [c for c, _ in cols]
    vals = ["'wt'", "'acme'"] + [v for _, v in cols]
    return f"INSERT INTO {t}({','.join(names)}) VALUES({','.join(vals)})"
tenant_rules_only(ds)
for t in ROOTS_028:
    ds.execute(filler_insert(ds, t))
check(ds, "UPDATE AiActions SET TenantId='default' WHERE WorkspaceId='wt'", False, "AiActions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE AiAllowancePeriods SET TenantId='default' WHERE WorkspaceId='wt'", False, "AiAllowancePeriods: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE AiUsageLedger SET TenantId='default' WHERE WorkspaceId='wt'", False, "AiUsageLedger: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE AiWorkspaceSettings SET TenantId='default' WHERE WorkspaceId='wt'", False, "AiWorkspaceSettings: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ApiTokens SET TenantId='default' WHERE WorkspaceId='wt'", False, "ApiTokens: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ApprovalPolicies SET TenantId='default' WHERE WorkspaceId='wt'", False, "ApprovalPolicies: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Approvals SET TenantId='default' WHERE WorkspaceId='wt'", False, "Approvals: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE AuditEvents SET TenantId='default' WHERE WorkspaceId='wt'", False, "AuditEvents: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE CabMeetingSeries SET TenantId='default' WHERE WorkspaceId='wt'", False, "CabMeetingSeries: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE CabMeetings SET TenantId='default' WHERE WorkspaceId='wt'", False, "CabMeetings: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE CatalogServices SET TenantId='default' WHERE WorkspaceId='wt'", False, "CatalogServices: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ChangeRequests SET TenantId='default' WHERE WorkspaceId='wt'", False, "ChangeRequests: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Clients SET TenantId='default' WHERE WorkspaceId='wt'", False, "Clients: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE CommTemplateLibrary SET TenantId='default' WHERE WorkspaceId='wt'", False, "CommTemplateLibrary: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ConnectorState SET TenantId='default' WHERE WorkspaceId='wt'", False, "ConnectorState: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE DeploymentControlActions SET TenantId='default' WHERE WorkspaceId='wt'", False, "DeploymentControlActions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Deployments SET TenantId='default' WHERE WorkspaceId='wt'", False, "Deployments: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE EmailOutbox SET TenantId='default' WHERE WorkspaceId='wt'", False, "EmailOutbox: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE EmailSuppressions SET TenantId='default' WHERE WorkspaceId='wt'", False, "EmailSuppressions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Environments SET TenantId='default' WHERE WorkspaceId='wt'", False, "Environments: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ExecDigestRecipients SET TenantId='default' WHERE WorkspaceId='wt'", False, "ExecDigestRecipients: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ExecDigestSends SET TenantId='default' WHERE WorkspaceId='wt'", False, "ExecDigestSends: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ExecDigestSettings SET TenantId='default' WHERE WorkspaceId='wt'", False, "ExecDigestSettings: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ExportJobs SET TenantId='default' WHERE WorkspaceId='wt'", False, "ExportJobs: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE FreezeWindows SET TenantId='default' WHERE WorkspaceId='wt'", False, "FreezeWindows: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubInstallations SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubInstallations: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubPullRequests SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubPullRequests: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubRepositories SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubRepositories: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubTags SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubTags: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Holidays SET TenantId='default' WHERE WorkspaceId='wt'", False, "Holidays: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE IcsTokens SET TenantId='default' WHERE WorkspaceId='wt'", False, "IcsTokens: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE IdempotencyKeys SET TenantId='default' WHERE WorkspaceId='wt'", False, "IdempotencyKeys: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ImportJobs SET TenantId='default' WHERE WorkspaceId='wt'", False, "ImportJobs: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE InboundWebhookDeliveries SET TenantId='default' WHERE WorkspaceId='wt'", False, "InboundWebhookDeliveries: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE InboundWebhookEndpoints SET TenantId='default' WHERE WorkspaceId='wt'", False, "InboundWebhookEndpoints: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE IngestKeys SET TenantId='default' WHERE WorkspaceId='wt'", False, "IngestKeys: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE JiraWritebackSettings SET TenantId='default' WHERE WorkspaceId='wt'", False, "JiraWritebackSettings: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE JiraWritebacks SET TenantId='default' WHERE WorkspaceId='wt'", False, "JiraWritebacks: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE MetricRollups SET TenantId='default' WHERE WorkspaceId='wt'", False, "MetricRollups: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE MetricSamples SET TenantId='default' WHERE WorkspaceId='wt'", False, "MetricSamples: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE NotificationPreferences SET TenantId='default' WHERE WorkspaceId='wt'", False, "NotificationPreferences: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Notifications SET TenantId='default' WHERE WorkspaceId='wt'", False, "Notifications: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ReleaseClientDates SET TenantId='default' WHERE WorkspaceId='wt'", False, "ReleaseClientDates: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ReleaseTrains SET TenantId='default' WHERE WorkspaceId='wt'", False, "ReleaseTrains: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ReleaseTypes SET TenantId='default' WHERE WorkspaceId='wt'", False, "ReleaseTypes: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ReleaseVersions SET TenantId='default' WHERE WorkspaceId='wt'", False, "ReleaseVersions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ScheduledReportRecipients SET TenantId='default' WHERE WorkspaceId='wt'", False, "ScheduledReportRecipients: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ScheduledReportSends SET TenantId='default' WHERE WorkspaceId='wt'", False, "ScheduledReportSends: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ScheduledReports SET TenantId='default' WHERE WorkspaceId='wt'", False, "ScheduledReports: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ServiceNowChanges SET TenantId='default' WHERE WorkspaceId='wt'", False, "ServiceNowChanges: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ServiceNowWritebackSettings SET TenantId='default' WHERE WorkspaceId='wt'", False, "ServiceNowWritebackSettings: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE SlackConnections SET TenantId='default' WHERE WorkspaceId='wt'", False, "SlackConnections: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE SlackEvents SET TenantId='default' WHERE WorkspaceId='wt'", False, "SlackEvents: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE SlackMessages SET TenantId='default' WHERE WorkspaceId='wt'", False, "SlackMessages: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE SlackUserLinks SET TenantId='default' WHERE WorkspaceId='wt'", False, "SlackUserLinks: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubProtectionApps SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubProtectionApps: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubProtectionRules SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubProtectionRules: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE GitHubProtectionDecisions SET TenantId='default' WHERE WorkspaceId='wt'", False, "GitHubProtectionDecisions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE SyncAlerts SET TenantId='default' WHERE WorkspaceId='wt'", False, "SyncAlerts: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE Teams SET TenantId='default' WHERE WorkspaceId='wt'", False, "Teams: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE ThresholdBreaches SET TenantId='default' WHERE WorkspaceId='wt'", False, "ThresholdBreaches: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE TrainTemplates SET TenantId='default' WHERE WorkspaceId='wt'", False, "TrainTemplates: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WebhookDeliveries SET TenantId='default' WHERE WorkspaceId='wt'", False, "WebhookDeliveries: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WebhookDeliveryAttempts SET TenantId='default' WHERE WorkspaceId='wt'", False, "WebhookDeliveryAttempts: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WebhookDestinations SET TenantId='default' WHERE WorkspaceId='wt'", False, "WebhookDestinations: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WebhookSubscriptions SET TenantId='default' WHERE WorkspaceId='wt'", False, "WebhookSubscriptions: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WorkspaceMembers SET TenantId='default' WHERE WorkspaceId='wt'", False, "WorkspaceMembers: a row moved to another tenant", expect=TN_MOVE)
check(ds, "UPDATE WorkspaceModules SET TenantId='default' WHERE WorkspaceId='wt'", False, "WorkspaceModules: a row moved to another tenant", expect=TN_MOVE)
for t in ROOTS_028:
    ds.execute(f"UPDATE {t} SET TenantId='acme' WHERE WorkspaceId='wt'")   # a write that leaves the tenant alone is accepted (a refusal here would raise)
# <<< UPGRADE 028 <<<
# >>> UPGRADE 030 (REOS-202): per-tenant secrets. TenantKeys holds only WRAPPED data keys; SecretAccessLog is append-only; a row's TenantId must exist and never change >>>
SECTION = "Per-tenant secrets: tenant keys and the secret access log (REOS-202)"
print(SECTION)
dk = db_fresh()
dk.execute("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", (NOW,))
dk.execute("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('beta','Beta','beta',?)", (NOW,))
dk.execute("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", (NOW,))
KEY = "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)"
K_ACTIVE = ('k1', 'acme', 1, 'Local', 'ReleaseMgmt.TenantKek.v1:acme:1', 1, 'd3JhcHBlZC1rZXk=', 'Active', NOW, 'rte')
check(dk, KEY, True, "a first active data key for a tenant", K_ACTIVE)
assert_true(dk.execute("SELECT TenantId, KeyVersion, Status, KekVersion, Version FROM TenantKeys WHERE Id='k1'").fetchone() == ('acme', 1, 'Active', 1, 1), "a key row starts at KeyVersion 1 and Version 1 with its wrapped key")
check(dk, KEY, False, "a second active key for the same tenant", ('k2', 'acme', 2, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Active', NOW, 'rte'), expect="UNIQUE")
check(dk, KEY, False, "the same key version twice for a tenant", ('k2', 'acme', 1, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'), expect="UNIQUE")
check(dk, KEY, True, "an active key of another tenant (one active key per tenant, not per host)", ('kb', 'beta', 1, 'Aws', 'arn:aws:kms:eu-west-1:111122223333:key/abc', 1, 'd3JhcHBlZA==', 'Active', NOW, None))
check(dk, KEY, True, "a retired key of the same tenant beside the active one", ('k0', 'acme', 3, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'))
check(dk, KEY, False, "a key version below 1", ('kx', 'acme', 0, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'), expect="CHECK")
check(dk, KEY, False, "a provider outside Local, Aws, Azure and Gcp", ('kx', 'acme', 9, 'Oracle', 'ref', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'), expect="CHECK")
check(dk, KEY, False, "a KEK version below 1", ('kx', 'acme', 9, 'Local', 'ref', 0, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'), expect="CHECK")
check(dk, KEY, False, "a key status outside Active, Retired and Destroyed", ('kx', 'acme', 9, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Gone', NOW, 'rte'), expect="CHECK")
check(dk, KEY, False, "a key with no KMS reference", ('kx', 'acme', 9, 'Local', '', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'rte'), expect="CHECK")
check(dk, KEY, False, "a key row for a creator who does not exist", ('kx', 'acme', 9, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Retired', NOW, 'nobody'), expect="FOREIGN KEY")
check(dk, KEY, False, "an active key with no wrapped data key", ('kx', 'acme', 9, 'Local', 'ref', 1, '', 'Active', NOW, 'rte'), expect="needs a wrapped data key")
check(dk, KEY, False, "a key for a tenant that does not exist is refused by the tenant rule before the foreign key", ('kx', 'nobody', 1, 'Local', 'ref', 1, 'd3JhcHBlZA==', 'Active', NOW, 'rte'), expect="must belong to an existing tenant")
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt) VALUES('kx','acme',9,'Local','ref','d3JhcHBlZA==','Destroyed',?)", False, "a destroyed key that still holds a wrapped key and has no destruction time", (NOW,), expect="CHECK")
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('kx','acme',9,'Local','ref','','Destroyed',?,?)", True, "a destroyed key has an empty wrapped key and a destruction time", (NOW, NOW))
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','','Destroyed',?,NULL)", False, "a destroyed key with no destruction time", (NOW,), expect="CHECK")
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','d3JhcHBlZA==','Retired',?,?)", False, "a key that is not destroyed but has a destruction time", (NOW, NOW), expect="CHECK")
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','','Destroyed',?,?)", True, "a second destroyed key (destroyed keys are not unique)", (NOW, NOW))
check(dk, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyReason) VALUES('kz','acme',11,'Local','ref','d3JhcHBlZA==','Retired',?,'')", False, "a blank destroy reason", (NOW,), expect="CHECK")
# rotation: the active key is retired (it still decrypts), a new one becomes active
check(dk, "UPDATE TenantKeys SET WrappedDataKey='' WHERE Id='k1'", False, "an active key emptied of its wrapped key", expect="needs a wrapped data key")
check(dk, "UPDATE TenantKeys SET Status='Active', WrappedDataKey='' WHERE Id='k0'", False, "a retired key made active with no wrapped key", expect="needs a wrapped data key")
check(dk, "UPDATE TenantKeys SET KekVersion=2, RewrappedAt=?, WrappedDataKey='bmV3LXdyYXA=', Version=Version+1 WHERE Id='k1'", True, "a KEK rotation rewraps the same data key under a new KEK version", (NOW,))
check(dk, "UPDATE TenantKeys SET KeyVersion=7 WHERE Id='k1'", False, "a key's version changed", expect="keeps its tenant, version, provider and creation time")
check(dk, "UPDATE TenantKeys SET ProviderKind='Gcp' WHERE Id='k1'", False, "a key's provider changed", expect="keeps its tenant, version, provider and creation time")
check(dk, "UPDATE TenantKeys SET CreatedAt='2020-01-01T00:00:00Z' WHERE Id='k1'", False, "a key's creation time changed", expect="keeps its tenant, version, provider and creation time")
check(dk, "UPDATE TenantKeys SET TenantId='beta' WHERE Id='k1'", False, "a key moved to another tenant", expect="cannot move to another tenant")
check(dk, "UPDATE TenantKeys SET TenantId='nobody' WHERE Id='k1'", False, "a key moved to a tenant that does not exist", expect="cannot move to another tenant")
check(dk, "UPDATE TenantKeys SET TenantId='acme' WHERE Id='k1'", True, "a write that leaves the tenant alone is accepted")
check(dk, "UPDATE TenantKeys SET Status='Retired', RetiredAt=?, Version=Version+1 WHERE Id='k1'", True, "the active key is retired", (NOW,))
check(dk, "UPDATE TenantKeys SET Status='Destroyed' WHERE Id='k1'", False, "a key marked destroyed while it still holds its wrapped key", expect="CHECK")
check(dk, "UPDATE TenantKeys SET Status='Destroyed', WrappedDataKey='', DestroyedAt=?, DestroyedByUserId='rte', DestroyReason='tenant offboarded', Version=Version+1 WHERE Id='k1'", True, "a retired key is destroyed: wrapped key cleared, time, person and reason recorded", (NOW,))
assert_true(dk.execute("SELECT Status, WrappedDataKey, DestroyReason FROM TenantKeys WHERE Id='k1'").fetchone() == ('Destroyed', '', 'tenant offboarded'), "a destroyed key holds no wrapped key")
check(dk, "UPDATE TenantKeys SET Status='Retired', RetiredAt=? WHERE Id='k1'", False, "a destroyed key brought back", (NOW,), expect="destroyed tenant key is final")
check(dk, "UPDATE TenantKeys SET WrappedDataKey='cmVzdXJyZWN0ZWQ=' WHERE Id='k1'", False, "a destroyed key given a wrapped key again", expect="destroyed tenant key is final")
check(dk, "UPDATE TenantKeys SET Version=Version+1 WHERE Id='k1'", False, "a destroyed key touched at all", expect="destroyed tenant key is final")
check(dk, "DELETE FROM TenantKeys WHERE Id='k1'", False, "a destroyed key deleted", expect="never deleted")
check(dk, "DELETE FROM TenantKeys WHERE Id='kb'", False, "an active key deleted", expect="never deleted")
check(dk, KEY, True, "a new active key after the old one was destroyed", ('k3', 'acme', 12, 'Local', 'ref', 1, 'bmV3LWtleQ==', 'Active', NOW, 'rte'))
# the access log: names and outcomes only, append-only
LOG = "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)"
check(dk, LOG, True, "a secret read is logged with its tenant, key, workspace and person", ('l1', 'acme', 'k3', 'connector:Jira', 'Read', 'Ok', 'rte', 'wt', NOW))
check(dk, LOG, True, "host-wide work is logged with no workspace, person or key", ('l2', 'acme', None, 'connector:Jira', 'Shred', 'Failed', None, None, NOW))
check(dk, LOG, False, "an operation outside the seven", ('lx', 'acme', None, 'connector:Jira', 'Peek', 'Ok', None, None, NOW), expect="CHECK")
check(dk, LOG, False, "an outcome outside Ok, Denied and Failed", ('lx', 'acme', None, 'connector:Jira', 'Read', 'Maybe', None, None, NOW), expect="CHECK")
check(dk, LOG, False, "a log row that names no secret", ('lx', 'acme', None, '', 'Read', 'Ok', None, None, NOW), expect="CHECK")
check(dk, LOG, False, "a log row for a person who does not exist", ('lx', 'acme', None, 'connector:Jira', 'Read', 'Ok', 'nobody', None, NOW), expect="FOREIGN KEY")
check(dk, LOG, False, "a log row for a key that does not exist", ('lx', 'acme', 'nokey', 'connector:Jira', 'Read', 'Ok', None, None, NOW), expect="FOREIGN KEY")
check(dk, LOG, False, "a log row for a workspace that does not exist", ('lx', 'acme', None, 'connector:Jira', 'Read', 'Ok', None, 'nowhere', NOW), expect="FOREIGN KEY")
check(dk, LOG, False, "a log row for a tenant that does not exist is refused by the tenant rule before the foreign key", ('lx', 'nobody', None, 'connector:Jira', 'Read', 'Denied', None, None, NOW), expect="must belong to an existing tenant")
check(dk, LOG, False, "a log row naming another tenant's key", ('lx', 'beta', 'k3', 'connector:Jira', 'Read', 'Denied', None, None, NOW), expect="cannot name the key of another tenant")
check(dk, LOG, False, "a log row of Acme's workspace stamped with another tenant", ('lx', 'beta', None, 'connector:Jira', 'Read', 'Denied', None, 'wt', NOW), expect="must belong to the tenant of its workspace")
check(dk, "UPDATE SecretAccessLog SET Outcome='Ok' WHERE Id='l2'", False, "a log row edited", expect="SecretAccessLog is append-only")
check(dk, "UPDATE SecretAccessLog SET TenantId='beta' WHERE Id='l2'", False, "a log row moved to another tenant", expect="SecretAccessLog is append-only")
check(dk, "DELETE FROM SecretAccessLog WHERE Id='l1'", False, "a log row deleted", expect="SecretAccessLog is append-only")
check(dk, "DELETE FROM Tenants WHERE Id='acme'", False, "a tenant that holds keys and log rows deleted", expect="FOREIGN KEY")
def index_columns(db, name):
    if DIALECT.name == "sqlite":
        return [r[2] for r in db.execute(f"PRAGMA index_info({name})").fetchall()]
    cur = db.conn.cursor()
    cur.execute("SELECT a.attname FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey) "
                "WHERE c.relname = %s AND c.relnamespace = current_schema()::regnamespace ORDER BY array_position(i.indkey::int2[], a.attnum)", (name,))
    return [r[0] for r in cur.fetchall()]
assert_true(index_columns(dk, 'IX_TenantKeys_Active') == ['TenantId'] and index_columns(dk, 'IX_SecretAccessLog_Tenant') == ['TenantId', 'OccurredAt'], "the two indexes exist: one active key per tenant, and the access log by tenant and time")
# <<< UPGRADE 030 <<<

# >>> UPGRADE 029 (REOS-200): per-tenant single sign-on and SCIM. Every table is the tenant's own and never crosses; an identity of one tenant cannot be bound to an account of another >>>
SECTION = "Per-tenant SSO and SCIM: connections, certificates, group-to-role table, SCIM tokens, users, groups, replay cache (REOS-200)"
print(SECTION)
d29 = db_fresh()
d29.executescript(f"""
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}'),('globex','Globex','globex','{NOW}');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{NOW}','acme'),('wg','Globex prod','globex-prod','{NOW}','globex');
INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme admin','RTE','acme'),('ub','b@acme.example','Acme two','Viewer','acme'),('ug','g@globex.example','Globex admin','RTE','globex');
""")
IDP = "INSERT INTO TenantIdentityProviders(Id,Protocol,Status,DisplayName,Issuer,ClientId,SsoUrl,CreatedByUserId,CreatedAt,TenantId,DefaultWorkspaceId) VALUES(?,?,?,?,?,?,?,'ua','" + NOW + "',?,?)"
CERT_PEM = '-----BEGIN CERTIFICATE-----' + 'A' * 120 + '-----END CERTIFICATE-----'
H1, H2 = 'a' * 64, 'b' * 64
check(d29, IDP, True, "an OIDC connection for Acme, still a draft", ('i1', 'Oidc', 'Draft', 'Acme Entra', 'https://login.example/acme/v2.0', 'client-1', None, 'acme', 'wa'))
check(d29, IDP, False, "a second connection for the same tenant", ('i2', 'Oidc', 'Draft', 'Again', 'https://login.example/acme2', 'c', None, 'acme', None), expect="UNIQUE")
check(d29, IDP, False, "another tenant's connection with an issuer already taken", ('i3', 'Oidc', 'Draft', 'Steal', 'https://login.example/acme/v2.0', 'c', None, 'globex', None), expect="UNIQUE")
check(d29, IDP, False, "a connection naming a workspace of another tenant to join", ('i3', 'Oidc', 'Draft', 'Globex', 'https://login.example/globex', 'c', None, 'globex', 'wa'), expect="must be a workspace of the tenant")
check(d29, "UPDATE TenantIdentityProviders SET DefaultWorkspaceId='wg' WHERE Id='i1'", False, "a connection pointed at another tenant's workspace", expect="must be a workspace of the tenant")
check(d29, IDP, False, "an active OIDC connection with no client id", ('i3', 'Oidc', 'Active', 'Globex', 'https://login.example/globex', None, None, 'globex', None), expect="CHECK")
check(d29, IDP, False, "an active SAML connection with no single sign-on address", ('i3', 'Saml', 'Draft', 'Globex', 'https://idp.example/globex', None, 'http://idp.example/sso', 'globex', None), expect="CHECK")
check(d29, IDP, False, "a SAML connection created active, with no certificate yet", ('i3', 'Saml', 'Active', 'Globex', 'https://idp.example/globex', None, 'https://idp.example/sso', 'globex', None), expect="without a trusted signing certificate")
check(d29, IDP, True, "a SAML connection for Globex, a draft", ('i3', 'Saml', 'Draft', 'Globex SAML', 'https://idp.example/globex', None, 'https://idp.example/sso', 'globex', 'wg'))
check(d29, "UPDATE TenantIdentityProviders SET Status='Active' WHERE Id='i3'", False, "a SAML connection turned on with no trusted certificate", expect="without a trusted signing certificate")
check(d29, "UPDATE TenantIdentityProviders SET EnforceSso=1 WHERE Id='i1'", False, "SSO enforced on a connection that is not active", expect="CHECK")
check(d29, "UPDATE TenantIdentityProviders SET Status='Active', EnforceSso=1 WHERE Id='i1'", True, "an OIDC connection turned on and enforced")
check(d29, "UPDATE TenantIdentityProviders SET TenantId='globex' WHERE Id='i1'", False, "a connection moved to another tenant", expect=TN_MOVE)
CERT = "INSERT INTO TenantIdpCertificates(Id,ProviderId,ThumbprintSha256,CertificatePem,NotBeforeAt,NotAfterAt,Status,RetiredAt,RetiredByUserId,AddedByUserId,AddedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,'ug','" + NOW + "',?)"
check(d29, CERT, False, "a certificate added to another tenant's connection", ('c1', 'i3', H1, CERT_PEM, '2026-01-01T00:00:00Z', '2028-01-01T00:00:00Z', 'Active', None, None, 'acme'), expect="tenant of its identity provider")
check(d29, CERT, False, "a certificate that expires before it starts", ('c1', 'i3', H1, CERT_PEM, '2028-01-01T00:00:00Z', '2026-01-01T00:00:00Z', 'Active', None, None, 'globex'), expect="CHECK")
check(d29, CERT, False, "a certificate that is not a certificate", ('c1', 'i3', H1, 'x' * 150, '2026-01-01T00:00:00Z', '2028-01-01T00:00:00Z', 'Active', None, None, 'globex'), expect="CHECK")
check(d29, CERT, True, "a signing certificate for Globex's connection", ('c1', 'i3', H1, CERT_PEM, '2026-01-01T00:00:00Z', '2028-01-01T00:00:00Z', 'Active', None, None, 'globex'))
check(d29, CERT, False, "the same certificate twice", ('c2', 'i3', H1, CERT_PEM, '2026-01-01T00:00:00Z', '2028-01-01T00:00:00Z', 'Active', None, None, 'globex'), expect="UNIQUE")
check(d29, "UPDATE TenantIdentityProviders SET Status='Active' WHERE Id='i3'", True, "a SAML connection turned on once it has a trusted certificate")
check(d29, "UPDATE TenantIdpCertificates SET Status='Retired', RetiredAt='" + NOW + "', RetiredByUserId='ug' WHERE Id='c1'", False, "the last trusted certificate of an active SAML connection retired", expect="add the new one first")
check(d29, CERT, True, "the new certificate added beside the old one (rotation)", ('c2', 'i3', H2, CERT_PEM, '2026-06-01T00:00:00Z', '2029-01-01T00:00:00Z', 'Active', None, None, 'globex'))
check(d29, "UPDATE TenantIdpCertificates SET Status='Retired', RetiredAt='" + NOW + "', RetiredByUserId='ug' WHERE Id='c1'", True, "the old certificate retired once another is trusted")
check(d29, CERT, True, "a third certificate, for the next rotation", ('c3', 'i3', 'c' * 64, CERT_PEM, '2026-06-01T00:00:00Z', '2030-01-01T00:00:00Z', 'Active', None, None, 'globex'))
check(d29, "UPDATE TenantIdpCertificates SET Status='Retired' WHERE Id='c3'", False, "a certificate retired without who and when", expect="CHECK")
check(d29, "UPDATE TenantIdpCertificates SET TenantId='acme' WHERE Id='c2'", False, "a certificate moved to another tenant", expect=TN_MOVE)

MAP = "INSERT INTO TenantGroupRoleMappings(Id,ExternalGroup,Role,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,'ua','" + NOW + "',?)"
check(d29, MAP, True, "a group mapped to a role", ('m1', 'release-managers', 'ReleaseManager', 'acme'))
check(d29, MAP, False, "the same group mapped twice in a tenant", ('m2', 'release-managers', 'RTE', 'acme'), expect="UNIQUE")
check(d29, MAP, True, "the same group name in another tenant", ('m3', 'release-managers', 'Viewer', 'globex'))
check(d29, MAP, False, "a group mapped to a role that does not exist", ('m4', 'x', 'Admin', 'acme'), expect="CHECK")
check(d29, "UPDATE TenantGroupRoleMappings SET TenantId='globex' WHERE Id='m1'", False, "a mapping moved to another tenant", expect=TN_MOVE)

TOK = "INSERT INTO ScimTokens(Id,Name,TokenPrefix,TokenSha256,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,?,'ua','" + NOW + "',?)"
check(d29, TOK, True, "a SCIM token (only its SHA-256)", ('t1', 'Entra', 'scim_ab', H1, 'acme'))
check(d29, TOK, False, "the same token hash twice", ('t2', 'Entra 2', 'scim_ab', H1, 'globex'), expect="UNIQUE")
check(d29, TOK, False, "a token hash that is not a SHA-256", ('t2', 'x', 'scim_ab', 'secret-token-in-clear', 'acme'), expect="CHECK")
check(d29, "UPDATE ScimTokens SET TenantId='globex' WHERE Id='t1'", False, "a SCIM token moved to another tenant", expect=TN_MOVE)

SU = "INSERT INTO ScimUsers(UserId,UserName,ExternalId,Active,DeprovisionedAt,ProvisionedAt,LastSyncedAt,TenantId) VALUES(?,?,?,?,?,'" + NOW + "','" + NOW + "',?)"
check(d29, SU, True, "a provisioned person of Acme", ('ua', 'a@acme.example', 'ext-1', 1, None, 'acme'))
check(d29, SU, False, "a person of Acme provisioned into Globex", ('ub', 'b@acme.example', 'ext-2', 1, None, 'globex'), expect="tenant of the provisioning")
check(d29, SU, False, "the same user name twice in a tenant", ('ub', 'A@ACME.EXAMPLE', 'ext-2', 1, None, 'acme'), expect="UNIQUE")
check(d29, SU, False, "the same external id twice in a tenant", ('ub', 'b@acme.example', 'ext-1', 1, None, 'acme'), expect="UNIQUE")
check(d29, SU, False, "an inactive person with no deprovisioning time", ('ub', 'b@acme.example', 'ext-2', 0, None, 'acme'), expect="CHECK")
check(d29, "UPDATE ScimUsers SET TenantId='globex' WHERE UserId='ua'", False, "a provisioned person moved to another tenant", expect=TN_MOVE)

SG = "INSERT INTO ScimGroups(Id,DisplayName,ExternalId,CreatedAt,LastChangedAt,TenantId) VALUES(?,?,?,'" + NOW + "','" + NOW + "',?)"
check(d29, SG, True, "a group pushed by Acme's identity provider", ('g1', 'release-managers', 'gx-1', 'acme'))
check(d29, SG, False, "the same group name twice in a tenant", ('g2', 'release-managers', 'gx-2', 'acme'), expect="UNIQUE")
check(d29, SG, True, "the same group name in another tenant", ('g3', 'release-managers', 'gx-1', 'globex'))
SM = "INSERT INTO ScimGroupMembers(GroupId,UserId,AddedAt,TenantId) VALUES(?,?,'" + NOW + "',?)"
check(d29, SM, True, "a person added to a group of the same tenant", ('g1', 'ua', 'acme'))
check(d29, SM, False, "a person of another tenant added to Acme's group", ('g1', 'ug', 'acme'), expect="one tenant")
check(d29, SM, False, "a person added to another tenant's group", ('g3', 'ua', 'globex'), expect="one tenant")
check(d29, SM, False, "the same person twice in a group", ('g1', 'ua', 'acme'), expect="UNIQUE")
check(d29, "UPDATE ScimGroups SET TenantId='globex' WHERE Id='g1'", False, "a group moved to another tenant", expect=TN_MOVE)
check(d29, "UPDATE ScimGroupMembers SET TenantId='globex' WHERE GroupId='g1'", False, "a membership moved to another tenant", expect=TN_MOVE)

RP = "INSERT INTO SsoAssertionReplays(TenantId,AssertionId,SeenAt,ExpiresAt) VALUES(?,?,'" + NOW + "','2099-01-01T00:00:00Z')"
check(d29, RP, True, "a SAML assertion id recorded", ('acme', '_abc123'))
check(d29, RP, False, "the same assertion id replayed to the same tenant", ('acme', '_abc123'), expect="UNIQUE")

# an identity of one tenant is never bound to an account of another (the connection's issuer belongs to one tenant)
check(d29, "UPDATE Users SET IdpIssuer='https://login.example/acme/v2.0', IdpSubject='sub-1' WHERE Id='ug'", False, "Acme's identity bound to a Globex account", expect="cannot be bound to an account of another tenant")
check(d29, "UPDATE Users SET IdpIssuer='https://login.example/acme/v2.0', IdpSubject='sub-1' WHERE Id='ua'", True, "Acme's identity bound to an Acme account")
check(d29, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId,IdpIssuer,IdpSubject) VALUES('uz','z@globex.example','Z','Viewer','globex','https://login.example/acme/v2.0','sub-9')", False, "a Globex account created already bound to Acme's identity", expect="cannot be bound to an account of another tenant")
check(d29, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId,IdpIssuer,IdpSubject) VALUES('uy','y@acme.example','Y','Viewer','acme','https://login.example/acme/v2.0','sub-8')", True, "an Acme account created bound to Acme's identity")
# <<< UPGRADE 029 <<<

# >>> UPGRADE 031 (REOS-201): durable job queue. A job is a tenant's own row, never moves, never changes what it is, and a finished job is never reopened >>>
SECTION = "Durable job queue: jobs, schedules, leases, idempotency, dead letters (REOS-201)"
print(SECTION)
d31 = db_fresh()
d31.executescript(f"""
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}'),('globex','Globex','globex','{NOW}');
""")
JB = "INSERT INTO Jobs(Id,Type,Payload,IdempotencyKey,Status,RunAt,AttemptCount,MaxAttempts,LeaseOwner,LeaseExpiresAt,StartedAt,FinishedAt,LastError,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,'" + NOW + "',?)"
Z = '2026-12-04T10:00:00Z'
check(d31, JB, True, "a queued job of Acme", ('j1', 'email.pass', '{}', 'email.pass:2026-12-04T10:00:00Z', 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'))
check(d31, JB, False, "the same key for the same type twice in a tenant", ('j2', 'email.pass', '{}', 'email.pass:2026-12-04T10:00:00Z', 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'), expect="UNIQUE")
check(d31, JB, True, "the same key in another tenant", ('j2', 'email.pass', '{}', 'email.pass:2026-12-04T10:00:00Z', 'Queued', Z, 0, 5, None, None, None, None, None, 'globex'))
check(d31, JB, True, "the same key for another type", ('j3', 'export.render', '{}', 'email.pass:2026-12-04T10:00:00Z', 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'))
check(d31, JB, True, "two jobs with no key", ('j4', 'export.render', '{"id":"e1"}', None, 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'))
check(d31, JB, True, "a second job with no key", ('j5', 'export.render', '{"id":"e2"}', None, 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'))
check(d31, JB, False, "a job of a tenant that does not exist", ('j6', 'x', '{}', None, 'Queued', Z, 0, 5, None, None, None, None, None, 'nobody'), expect="FOREIGN KEY")
check(d31, JB, False, "a type with a capital letter", ('j6', 'Email.Pass', '{}', None, 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a payload that is not JSON", ('j6', 'x', 'not json', None, 'Queued', Z, 0, 5, None, None, None, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a status that does not exist", ('j6', 'x', '{}', None, 'Stuck', Z, 0, 5, None, None, None, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a running job with no lease", ('j6', 'x', '{}', None, 'Running', Z, 1, 5, None, None, Z, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a queued job holding a lease", ('j6', 'x', '{}', None, 'Queued', Z, 0, 5, 'host-a', Z, None, None, None, 'acme'), expect="CHECK")
check(d31, JB, True, "a running job with its lease", ('j6', 'x', '{}', None, 'Running', Z, 1, 5, 'host-a:1', '2026-12-04T10:05:00Z', Z, None, None, 'acme'))
check(d31, JB, False, "a done job with no finish time", ('j7', 'x', '{}', None, 'Done', Z, 1, 5, None, None, Z, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a queued job with a finish time", ('j7', 'x', '{}', None, 'Queued', Z, 0, 5, None, None, None, Z, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a dead letter that says nothing about why", ('j7', 'x', '{}', None, 'DeadLetter', Z, 5, 5, None, None, Z, Z, None, 'acme'), expect="CHECK")
check(d31, JB, False, "a retrying job that says nothing about why", ('j7', 'x', '{}', None, 'Retrying', Z, 1, 5, None, None, Z, None, None, 'acme'), expect="CHECK")
check(d31, JB, False, "more attempts than are allowed", ('j7', 'x', '{}', None, 'Queued', Z, 6, 5, None, None, None, None, None, 'acme'), expect="CHECK")
check(d31, JB, True, "a dead letter with its reason", ('j7', 'x', '{}', None, 'DeadLetter', Z, 5, 5, None, None, Z, Z, 'The provider refused five times', 'acme'))
check(d31, JB, True, "a retrying job with its reason", ('j8', 'x', '{}', None, 'Retrying', Z, 1, 5, None, None, Z, None, 'timeout', 'acme'))
check(d31, "UPDATE Jobs SET TenantId='globex' WHERE Id='j1'", False, "a job moved to another tenant", expect=TN_MOVE)
check(d31, "UPDATE Jobs SET Type='export.render' WHERE Id='j1'", False, "a queued job turned into another type", expect="never change after it is queued")
check(d31, "UPDATE Jobs SET Payload='{\"x\":1}' WHERE Id='j1'", False, "a queued job given another payload", expect="never change after it is queued")
check(d31, "UPDATE Jobs SET IdempotencyKey='other' WHERE Id='j1'", False, "a queued job given another key", expect="never change after it is queued")
check(d31, "UPDATE Jobs SET Type=Type, Payload=Payload WHERE Id='j1'", True, "a write that leaves the job's identity alone")
check(d31, "UPDATE Jobs SET Status='Running', AttemptCount=1, LeaseOwner='host-a:1', LeaseExpiresAt='2026-12-04T10:05:00Z', StartedAt='" + Z + "' WHERE Id='j1'", True, "a job claimed")
check(d31, "UPDATE Jobs SET Status='Done', LeaseOwner=NULL, LeaseExpiresAt=NULL, FinishedAt='" + Z + "' WHERE Id='j1'", True, "a job finished")
check(d31, "UPDATE Jobs SET Status='Queued', FinishedAt=NULL WHERE Id='j1'", False, "a finished job reopened", expect="cannot be reopened")
check(d31, "UPDATE Jobs SET Status='Discarded' WHERE Id='j1'", False, "a finished job discarded afterwards", expect="cannot be reopened")
check(d31, "UPDATE Jobs SET Status='Discarded', FinishedAt='" + Z + "' WHERE Id='j7'", True, "a dead letter discarded by a person")
check(d31, JB, True, "another dead letter", ('j9', 'x', '{}', None, 'DeadLetter', Z, 5, 5, None, None, Z, Z, 'gave up', 'acme'))
check(d31, "UPDATE Jobs SET Status='Running', LeaseOwner='h', LeaseExpiresAt='" + Z + "', FinishedAt=NULL WHERE Id='j9'", False, "a dead letter put straight back to running", expect="can only be requeued or discarded")
check(d31, "UPDATE Jobs SET Status='Retrying', FinishedAt=NULL WHERE Id='j9'", False, "a dead letter put back to retrying", expect="can only be requeued or discarded")
check(d31, "UPDATE Jobs SET Status='Queued', AttemptCount=0, FinishedAt=NULL, LastError=NULL WHERE Id='j9'", True, "a dead letter requeued by a person")
SCH = "INSERT INTO JobSchedules(Id,Name,Type,Payload,IntervalSeconds,NextRunAt,Enabled,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,'" + NOW + "',?)"
check(d31, SCH, True, "a schedule", ('s1', 'email.pass', 'email.pass', '{}', 30, Z, 1, 'default'))
check(d31, SCH, False, "the same schedule name twice in a tenant", ('s2', 'email.pass', 'email.pass', '{}', 30, Z, 1, 'default'), expect="UNIQUE")
check(d31, SCH, True, "the same schedule name in another tenant", ('s2', 'email.pass', 'email.pass', '{}', 30, Z, 1, 'acme'))
check(d31, SCH, False, "a schedule that runs every zero seconds", ('s3', 'x', 'x', '{}', 0, Z, 1, 'acme'), expect="CHECK")
check(d31, SCH, False, "a schedule that is neither on nor off", ('s3', 'x', 'x', '{}', 30, Z, 2, 'acme'), expect="CHECK")
check(d31, "UPDATE JobSchedules SET TenantId='globex' WHERE Id='s2'", False, "a schedule moved to another tenant", expect=TN_MOVE)
check(d31, "UPDATE JobSchedules SET NextRunAt='2026-12-04T10:00:30Z' WHERE Id='s1' AND NextRunAt='" + Z + "'", True, "a slot taken: the schedule moves forward only if it is still where it was")
n_before = d31.execute("SELECT COUNT(*) FROM JobSchedules WHERE NextRunAt='2026-12-04T10:00:30Z'").fetchone()[0]
cur = d31.execute("UPDATE JobSchedules SET NextRunAt='2026-12-04T10:01:00Z' WHERE Id='s1' AND NextRunAt='" + Z + "'")
assert_true(cur.rowcount == 0 and n_before == 1, "a second host taking the same slot changes nothing (the compare-and-set that makes a slot run once)")
# <<< UPGRADE 031 <<<

# >>> UPGRADE 032 (REOS-172, D61): Microsoft 365: Entra app settings, Outlook calendar events and Teams posts. Own block so a merge with another session's tests is a paste. >>>
SECTION = "Microsoft 365: settings, the calendar and Teams ledger, consent, approval (D61, REOS-172)"
print(SECTION)
d32 = db_fresh()
d32.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30','{NOW}','{NOW}','w2');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30','{NOW}','{NOW}'),('t3','R26.12','2026-12-15','{NOW}','{NOW}');
""")
G1, G2 = 'a1b2c3d4-0000-4000-8000-000000000001', 'a1b2c3d4-0000-4000-8000-000000000002'
CH = '19:abc123@thread.tacv2'
H32, H32B = 'a' * 64, 'b' * 64
MI = ("INSERT INTO Microsoft365Items(Id,WorkspaceId,Target,SubjectType,SubjectId,ReleaseTrainId,Operation,ExternalId,CorrelationKey,DesiredValue,DesiredHash,AppliedHash,Status,ApprovedByUserId,ApprovedAt,AppliedAt,ClosedAt,CreatedAt) "
      "VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)")
def mi(i, ws='default', target='OutlookEvent', typ='DeploymentWindow', subj=None, train='t1', op='Create', ext=None, key=None, value='{"subject":"R"}', h=H32, applied=None, status='Pending', by=None, at=None, applied_at=None, closed=None):
    return (i, ws, target, typ, subj or f'sub-{i}', train, op, ext, key or f'{i}-window@releasemgmt', value, h, applied, status, by, at, applied_at, closed, NOW)
check(d32, "INSERT INTO Microsoft365Settings(WorkspaceId) VALUES('default')", True, "a settings row defaults to write-back OFF with approval required and nothing connected")
assert_true(d32.execute("SELECT WriteEnabled, RequireApproval, OutlookEnabled, TeamsEnabled, ConsentStatus FROM Microsoft365Settings").fetchone() == (0, 1, 0, 0, 'NotConnected'), "the defaults: off, approval required, both targets off, not connected")
check(d32, "UPDATE Microsoft365Settings SET WriteEnabled=1 WHERE WorkspaceId='default'", False, "write-back on without who and when", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', OutlookEnabled=1, CalendarLabel='Releases' WHERE WorkspaceId='default'", False, "write-back on without a directory and an app", (NOW,), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=? WHERE WorkspaceId='default'", False, "write-back on with nothing to write", (NOW, G1, G2), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=?, TeamsEnabled=1 WHERE WorkspaceId='default'", False, "posts switched on without a named team and channel", (NOW, G1, G2), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=?, OutlookEnabled=1 WHERE WorkspaceId='default'", False, "calendar writes switched on without a calendar label for the confirmation", (NOW, G1, G2), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET ClientId='not-a-guid' WHERE WorkspaceId='default'", False, "a client id that is not a GUID", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET EntraTenantId=? WHERE WorkspaceId='default'", False, "a directory id with capitals", ('A1B2C3D4-0000-4000-8000-000000000001',), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET ChannelId='general' WHERE WorkspaceId='default'", False, "a channel id that is not a Teams thread id", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET ConsentStatus='Maybe' WHERE WorkspaceId='default'", False, "a consent status outside the three", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET ConsentStatus='Granted' WHERE WorkspaceId='default'", False, "consent granted with no time it was granted", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET ConsentedAt=? WHERE WorkspaceId='default'", False, "a consent time while nothing is connected", (NOW,), expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET RequireApproval=2 WHERE WorkspaceId='default'", False, "approval flag outside 0/1", expect="CHECK")
check(d32, "UPDATE Microsoft365Settings SET WorkspaceId='w2' WHERE WorkspaceId='default'", False, "settings moved to another workspace", expect="cannot move to another workspace")
check(d32, "UPDATE Microsoft365Settings SET TenantId='acme' WHERE WorkspaceId='default'", False, "settings moved to another tenant", expect=TN_MOVE)
check(d32, "INSERT INTO Microsoft365Settings(WorkspaceId,TenantId) VALUES('w2','acme')", False, "settings of the EU workspace stamped with another tenant's id", expect=TN_INSERT)
check(d32, "UPDATE Microsoft365Settings SET ConsentStatus='Granted', ConsentedAt=?, ConsentedByUserId='rte', EntraTenantId=?, ClientId=?, TeamsEnabled=1, TeamId=?, ChannelId=?, ChannelLabel='Release management / General' WHERE WorkspaceId='default'", True,
      "consent granted and a team and channel named (still switched off)", (NOW, G1, G2, G1, CH))
check(d32, MI, True, "a calendar event owed to Outlook starts Pending", mi('m1', typ='DeploymentWindow', subj='win1'))
check(d32, MI, True, "a release's target date is a calendar event too", mi('m1d', typ='ReleaseTargetDate', subj='t1', key='t1-target@releasemgmt'))
check(d32, MI, False, "the same release window queued twice", mi('m1b', typ='DeploymentWindow', subj='win1'), expect="UNIQUE")
check(d32, MI, True, "the same subject id in another workspace is another row", mi('m1c', ws='w2', train='tw2', typ='DeploymentWindow', subj='win1'))
check(d32, MI, False, "a calendar subject sent to Teams", mi('mx', target='TeamsPost', typ='FreezeWindow'), expect="CHECK")
check(d32, MI, False, "an announcement written to the calendar", mi('mx', target='OutlookEvent', typ='ReleaseAnnouncement'), expect="CHECK")
check(d32, MI, False, "a Teams post that is an Update", mi('mx', target='TeamsPost', typ='ReleaseAnnouncement', op='Update', ext='msg1'), expect="CHECK")
check(d32, MI, False, "an Update of an event Microsoft has never made", mi('mx', op='Update', subj='win9'), expect="CHECK")
check(d32, MI, False, "a Delete of an event Microsoft has never made", mi('mx', op='Delete', subj='win9'), expect="CHECK")
check(d32, MI, False, "a calendar event in the Sending state", mi('mx', subj='win9', status='Sending', by='rte', at=NOW), expect="CHECK")
check(d32, MI, False, "a Pending item that carries an approval time", mi('mx', subj='win9', at=NOW), expect="CHECK")
check(d32, MI, False, "an Approved item with no approval time", mi('mx', subj='win9', status='Approved', by='rte'), expect="CHECK")
check(d32, MI, False, "an Applied item that does not hold what it was given", mi('mx', subj='win9', status='Applied', by='rte', at=NOW, applied=H32B, applied_at=NOW, ext='ev1'), expect="CHECK")
check(d32, MI, False, "an Applied item with no Microsoft id", mi('mx', subj='win9', status='Applied', by='rte', at=NOW, applied=H32, applied_at=NOW), expect="CHECK")
check(d32, MI, False, "an item closed without being applied", mi('mx', subj='win9', closed=NOW), expect="CHECK")
check(d32, MI, False, "a hash that is not 64 hex characters", mi('mx', subj='win9', h='xyz'), expect="CHECK")
check(d32, MI, False, "a desired value that is not JSON", mi('mx', subj='win9', value='not json'), expect="CHECK")
check(d32, MI, False, "an event of a release in another workspace", mi('mx', subj='win9', train='tw2'), expect="release belongs to another workspace")
check(d32, "INSERT INTO Microsoft365Items(Id,WorkspaceId,TenantId,Target,SubjectType,SubjectId,Operation,CorrelationKey,DesiredValue,DesiredHash,Status,CreatedAt) VALUES('mt','default','acme','OutlookEvent','FreezeWindow','fz1','Create','fz1-freeze@releasemgmt','{}',?, 'Pending',?)", False, "an item of the default workspace stamped with another tenant", (H32, NOW), expect=TN_INSERT)
check(d32, MI, False, "an item written already Approved with no person while approval is required", mi('mx', subj='win9', status='Approved', at=NOW), expect="requires a person to approve")
check(d32, "UPDATE Microsoft365Items SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='m1'", True, "a person approves the event", (NOW,))
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", False, "applied while write-back is OFF", (NOW,), expect="switched off")
d32.execute("UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", (NOW,))
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", False, "an event sent while the calendar target is switched off", (NOW,), expect="target is switched off")
d32.execute("UPDATE Microsoft365Settings SET ConsentStatus='Revoked', OutlookEnabled=1, CalendarLabel='Release calendar' WHERE WorkspaceId='default'")
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", False, "applied after Microsoft revoked the consent", (NOW,), expect="consent is not granted")
d32.execute("UPDATE Microsoft365Settings SET ConsentStatus='Granted' WHERE WorkspaceId='default'")
check(d32, MI, True, "another event, still waiting for approval", mi('m4', typ='FreezeWindow', subj='fz4', train=None, key='fz4-freeze@releasemgmt'))
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ApprovedByUserId='rm', ApprovedAt=? WHERE Id='m4'", False, "applied without ever being approved", (NOW, NOW), expect="sent only after it was approved")
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", True, "an approved Create applied once consent and the target are on: Microsoft's id is recorded", (NOW,))
check(d32, "UPDATE Microsoft365Items SET ExternalId='ev2' WHERE Id='m1'", False, "the Microsoft id rewritten", expect="keeps what it is about, its key and its Microsoft id")
check(d32, "UPDATE Microsoft365Items SET SubjectId='win2' WHERE Id='m1'", False, "an item pointed at another subject", expect="keeps what it is about, its key and its Microsoft id")
check(d32, "UPDATE Microsoft365Items SET CorrelationKey='other-key-0000' WHERE Id='m1'", False, "the correlation key rewritten", expect="keeps what it is about, its key and its Microsoft id")
check(d32, "UPDATE Microsoft365Items SET ReleaseTrainId='t2' WHERE Id='m1'", False, "an item moved to another release", expect="keeps what it is about, its key and its Microsoft id")
check(d32, "UPDATE Microsoft365Items SET WorkspaceId='w2' WHERE Id='m1'", False, "an item moved to another workspace", expect="cannot move to another workspace")
check(d32, "UPDATE Microsoft365Items SET TenantId='acme' WHERE Id='m1'", False, "an item moved to another tenant", expect=TN_MOVE)
check(d32, "UPDATE Microsoft365Items SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"subject\":\"R2\"}' WHERE Id='m1'", True, "a moved date is queued as an Update, Pending again (the applied hash stays)", (H32B,))
check(d32, "UPDATE Microsoft365Items SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", False, "approved with no person while approval is required", (NOW,), expect="requires a person to approve")
d32.execute("UPDATE Microsoft365Settings SET RequireApproval=0 WHERE WorkspaceId='default'")
check(d32, "UPDATE Microsoft365Items SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", True, "approved with no person once approval is switched off", (NOW,))
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='m1'", True, "the Update is applied", (NOW,))
check(d32, "UPDATE Microsoft365Items SET Operation='Delete', Status='Approved', DesiredHash=?, DesiredValue='{}', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", True, "the subject is gone: a Delete is queued and approved", (H32, NOW))
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ClosedAt=? WHERE Id='m1'", True, "the Delete is applied: the item is closed", (NOW, NOW))
check(d32, "UPDATE Microsoft365Items SET Operation='Update', Status='Approved' WHERE Id='m1'", False, "a closed item written again", expect="closed Microsoft 365 item is not written again")
d32.execute("UPDATE Microsoft365Settings SET RequireApproval=1 WHERE WorkspaceId='default'")
check(d32, MI, True, "an announcement queued for the channel", mi('p1', target='TeamsPost', typ='ReleaseAnnouncement', subj='ann1', key='releaseos:post:ann1'))
check(d32, "UPDATE Microsoft365Items SET Status='Sending', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='p1'", False, "a post put in flight without approval", (NOW,), expect="sent only after it was approved")
check(d32, "UPDATE Microsoft365Items SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='p1'", True, "a person approves the post", (NOW,))
check(d32, "UPDATE Microsoft365Items SET Status='Sending' WHERE Id='p1'", True, "the post is in flight")
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='msg1' WHERE Id='p1'", False, "a post applied but not closed (it is made once)", (NOW,), expect="CHECK")
check(d32, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='msg1', ClosedAt=? WHERE Id='p1'", True, "the post is made and closed", (NOW, NOW))
check(d32, "UPDATE Microsoft365Items SET Status='Failed', LastError='again' WHERE Id='p1'", False, "a made post written again", expect="closed Microsoft 365 item is not written again")
d32.execute("UPDATE Microsoft365Settings SET TeamsEnabled=0 WHERE WorkspaceId='default'")
check(d32, MI, True, "an approval request queued for the channel", mi('p2', target='TeamsPost', typ='ApprovalRequest', subj='apr1', key='releaseos:post:apr1', status='Approved', by='rm', at=NOW))
check(d32, "UPDATE Microsoft365Items SET Status='Sending' WHERE Id='p2'", False, "a post sent while the Teams target is switched off", expect="target is switched off")
check(d32, "UPDATE Microsoft365Items SET Status='Failed', LastError='Microsoft 365 answered with HTTP 400' WHERE Id='p2'", True, "a write Microsoft refused for good")
check(d32, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al32','SyncEngine','AuthFailed','fp32','Microsoft 365 refused the refresh token: consent may have been revoked',?,?)", True, "a revoked consent can be raised as an alert", (NOW, NOW))
# <<< UPGRADE 032 <<<

# >>> UPGRADE 033 (REOS-173): Slack app. A connection is one Slack workspace of one ReleaseOS workspace, opt-in; a disabled connector sends nothing; links, messages and events never move >>>
SECTION = "Slack app: connections, user links, the message outbox and the verified-event record (REOS-173)"
print(SECTION)
d33 = db_fresh()
d33.executescript(f"""
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}'),('globex','Globex','globex','{NOW}');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{NOW}','acme'),('wb','Acme test','acme-test','{NOW}','acme'),('wg','Globex','globex','{NOW}','globex');
INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme'),('ug','g@globex.example','Globex RTE','RTE','globex');
""")
SC = "INSERT INTO SlackConnections(Id,WorkspaceId,SlackTeamId,SlackTeamName,BotUserId,Status,AnnouncementChannelId,AnnouncementChannelName,StatusChannelId,StatusChannelName,CredentialsSetAt,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,'" + NOW + "',?)"
check(d33, SC, True, "a connection starts Disabled with no credentials verified", ('c1', 'wa', 'T01ACME', 'Acme', None, 'Disabled', None, None, None, None, None, 'ua', 'acme'))
assert_true(d33.execute("SELECT Status, CredentialVersion, Version FROM SlackConnections WHERE Id='c1'").fetchone() == ('Disabled', 1, 1), "a new connection is Disabled (opt-in), at credential version 1")
check(d33, SC, False, "a second live connection for the same ReleaseOS workspace", ('c2', 'wa', 'T02ACME', 'Acme 2', None, 'Disabled', None, None, None, None, None, 'ua', 'acme'), expect="UNIQUE")
check(d33, SC, False, "the same Slack workspace connected twice", ('c2', 'wb', 'T01ACME', 'Acme', None, 'Disabled', None, None, None, None, None, 'ua', 'acme'), expect="UNIQUE")
check(d33, SC, True, "another ReleaseOS workspace with its own Slack workspace", ('c2', 'wb', 'T02ACME', 'Acme test', 'U0BOT2', 'Active', 'C0ANN', 'announcements', 'C0STAT', 'release-status', NOW, 'ua', 'acme'))
check(d33, SC, False, "an Active connection whose credentials were never verified", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Active', None, None, None, None, None, 'ug', 'globex'), expect="CHECK")
check(d33, SC, False, "a team id that is not a Slack team id", ('c3', 'wg', 'x1', 'Globex', None, 'Disabled', None, None, None, None, None, 'ug', 'globex'), expect="CHECK")
check(d33, SC, False, "a channel id with no channel name", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Disabled', 'C0ANN', None, None, None, None, 'ug', 'globex'), expect="CHECK")
check(d33, SC, False, "a channel id that is not a channel id", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Disabled', 'U0ANN', 'announcements', None, None, None, 'ug', 'globex'), expect="CHECK")
check(d33, SC, False, "a status that does not exist", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Paused', None, None, None, None, None, 'ug', 'globex'), expect="CHECK")
check(d33, SC, False, "a connection of a tenant that does not exist", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Disabled', None, None, None, None, None, 'ug', 'nobody'), expect=TN_INSERT)
check(d33, SC, False, "a connection of Globex stamped into Acme's workspace", ('c3', 'wa', 'T03GLOBEX', 'Globex', None, 'Disabled', None, None, None, None, None, 'ug', 'globex'), expect=TN_INSERT)
check(d33, SC, True, "a connection of Globex in Globex's workspace", ('c3', 'wg', 'T03GLOBEX', 'Globex', None, 'Disabled', None, None, None, None, None, 'ug', 'globex'))
check(d33, "UPDATE SlackConnections SET WorkspaceId='wb' WHERE Id='c1'", False, "a connection moved to another workspace", expect="cannot move to another workspace")
check(d33, "UPDATE SlackConnections SET TenantId='globex' WHERE Id='c1'", False, "a connection moved to another tenant", expect=TN_MOVE)
check(d33, "UPDATE SlackConnections SET SlackTeamId='T09OTHER' WHERE Id='c1'", False, "a connection pointed at another Slack workspace", expect="keeps its Slack workspace")
check(d33, "UPDATE SlackConnections SET SlackTeamId=SlackTeamId, Status='Active', BotUserId='U0BOT1', CredentialsSetAt='" + NOW + "', CredentialVersion=2, Version=2 WHERE Id='c1'", True, "a connection verified and enabled")
check(d33, "UPDATE SlackConnections SET Status='Revoked' WHERE Id='c2'", True, "a connection revoked")
check(d33, "UPDATE SlackConnections SET Status='Active' WHERE Id='c2'", False, "a revoked connection brought back", expect="revoked Slack connection is final")
check(d33, "UPDATE SlackConnections SET Status='Disabled' WHERE Id='c2'", False, "a revoked connection disabled instead", expect="revoked Slack connection is final")
check(d33, SC, True, "the Slack workspace of a revoked connection can be connected again as a new connection", ('c4', 'wb', 'T02ACME', 'Acme test', None, 'Disabled', None, None, None, None, None, 'ua', 'acme'))
# user links
SU = "INSERT INTO SlackUserLinks(Id,WorkspaceId,ConnectionId,SlackUserId,UserId,VerifiedEmail,Status,LinkedAt,RevokedAt,TenantId) VALUES(?,?,?,?,?,?,?,'" + NOW + "',?,?)"
check(d33, SU, True, "a Slack user linked to an Acme person", ('l1', 'wa', 'c1', 'U0ALICE', 'ua', 'a@acme.example', 'Active', None, 'acme'))
check(d33, SU, False, "the same Slack user linked twice at once", ('l2', 'wa', 'c1', 'U0ALICE', 'ua', 'a@acme.example', 'Active', None, 'acme'), expect="UNIQUE")
check(d33, SU, False, "a link of another workspace to this connection", ('l2', 'wb', 'c1', 'U0BOB', 'ua', 'a@acme.example', 'Active', None, 'acme'), expect="belongs to another workspace")
check(d33, SU, False, "a link to a person of another tenant", ('l2', 'wa', 'c1', 'U0BOB', 'ug', 'g@globex.example', 'Active', None, 'acme'), expect="own tenant")
check(d33, SU, False, "an email that is not lower case", ('l2', 'wa', 'c1', 'U0BOB', 'ua', 'A@Acme.example', 'Active', None, 'acme'), expect="CHECK")
check(d33, SU, False, "a Slack user id that is not a user id", ('l2', 'wa', 'c1', 'C0BOB', 'ua', 'a@acme.example', 'Active', None, 'acme'), expect="CHECK")
check(d33, SU, False, "a revoked link with no revocation time", ('l2', 'wa', 'c1', 'U0BOB', 'ua', 'a@acme.example', 'Revoked', None, 'acme'), expect="CHECK")
check(d33, "UPDATE SlackUserLinks SET WorkspaceId='wb' WHERE Id='l1'", False, "a link moved to another workspace", expect="cannot move to another workspace")
check(d33, "UPDATE SlackUserLinks SET TenantId='globex' WHERE Id='l1'", False, "a link moved to another tenant", expect=TN_MOVE)
check(d33, "UPDATE SlackUserLinks SET UserId='rte' WHERE Id='l1'", False, "a link handed to another person", expect="keeps its Slack user and its person")
check(d33, "UPDATE SlackUserLinks SET SlackUserId='U0EVE' WHERE Id='l1'", False, "a link handed to another Slack user", expect="keeps its Slack user and its person")
check(d33, "UPDATE SlackUserLinks SET LastUsedAt='" + NOW + "', Version=2 WHERE Id='l1'", True, "a link stamped as used")
check(d33, "UPDATE SlackUserLinks SET Status='Revoked', RevokedAt='" + NOW + "', RevokedByUserId='ua', Version=3 WHERE Id='l1'", True, "a link revoked")
check(d33, "UPDATE SlackUserLinks SET Status='Active', RevokedAt=NULL WHERE Id='l1'", False, "a revoked link reactivated", expect="revoked Slack link is final")
check(d33, SU, True, "the same Slack user linked again after the first link was revoked", ('l3', 'wa', 'c1', 'U0ALICE', 'ua', 'a@acme.example', 'Active', None, 'acme'))
# messages
SM = "INSERT INTO SlackMessages(Id,WorkspaceId,ConnectionId,Kind,ChannelId,ChannelName,SubjectType,SubjectId,Text,Status,SlackTs,AttemptCount,LastError,CreatedByUserId,CreatedAt,SentAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,'ua','" + NOW + "',?,?)"
check(d33, SM, True, "an announcement queued for an Active connection", ('m1', 'wa', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, 'Release R26.12 goes live Friday', 'Queued', None, 0, None, None, 'acme'))
check(d33, SM, False, "a message queued for a Disabled connection", ('m2', 'wg', 'c3', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'globex'), expect="sends nothing")
check(d33, SM, False, "a message queued for a Revoked connection", ('m2', 'wb', 'c2', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'acme'), expect="sends nothing")
check(d33, SM, False, "a message of another workspace on this connection", ('m2', 'wb', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'acme'), expect="belongs to another workspace")
check(d33, SM, False, "a message stamped with another tenant", ('m2', 'wa', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'globex'), expect=TN_INSERT)
check(d33, SM, False, "an empty message", ('m2', 'wa', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, '   ', 'Queued', None, 0, None, None, 'acme'), expect="CHECK")
check(d33, SM, False, "a kind that does not exist", ('m2', 'wa', 'c1', 'Broadcast', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'acme'), expect="CHECK")
check(d33, SM, False, "a sent message with no Slack timestamp", ('m2', 'wa', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Sent', None, 1, None, NOW, 'acme'), expect="CHECK")
check(d33, SM, False, "a failed message that says nothing about why", ('m2', 'wa', 'c1', 'Announcement', 'C0ANN', 'announcements', None, None, 'hello', 'Failed', None, 5, None, None, 'acme'), expect="CHECK")
check(d33, SM, False, "an approval prompt with no approval to decide", ('m2', 'wa', 'c1', 'ApprovalPrompt', 'C0ANN', 'announcements', None, None, 'hello', 'Queued', None, 0, None, None, 'acme'), expect="CHECK")
check(d33, SM, False, "a subject type with no subject id", ('m2', 'wa', 'c1', 'Status', 'C0STAT', 'release-status', 'Release', None, 'hello', 'Queued', None, 0, None, None, 'acme'), expect="CHECK")
check(d33, SM, True, "an approval prompt for an approval", ('m3', 'wa', 'c1', 'ApprovalPrompt', 'C0ANN', 'announcements', 'Approval', 'ap1', 'Approval needed: R26.12 to Production', 'Queued', None, 0, None, None, 'acme'))
check(d33, "UPDATE SlackMessages SET WorkspaceId='wb' WHERE Id='m1'", False, "a message moved to another workspace", expect="cannot move to another workspace")
check(d33, "UPDATE SlackMessages SET TenantId='globex' WHERE Id='m1'", False, "a message moved to another tenant", expect=TN_MOVE)
check(d33, "UPDATE SlackMessages SET Text='something else' WHERE Id='m1'", False, "a queued message reworded after it was confirmed", expect="never change after it is queued")
check(d33, "UPDATE SlackMessages SET ChannelId='C0ELSE' WHERE Id='m1'", False, "a queued message sent to another channel after it was confirmed", expect="never change after it is queued")
check(d33, "UPDATE SlackMessages SET Status='Queued', AttemptCount=1, LastError='ratelimited', Version=2 WHERE Id='m1'", True, "a try recorded on a queued message")
check(d33, "UPDATE SlackMessages SET Status='Sent', SlackTs='1733310000.000100', SentAt='" + NOW + "', AttemptCount=2, Version=3 WHERE Id='m1'", True, "a message sent")
check(d33, "UPDATE SlackMessages SET Status='Queued', SlackTs=NULL, SentAt=NULL WHERE Id='m1'", False, "a sent message queued again", expect="sent Slack message is final")
check(d33, "UPDATE SlackMessages SET SlackTs='1733310000.000999' WHERE Id='m1'", False, "a sent message given another Slack timestamp", expect="sent Slack message is final")
check(d33, "UPDATE SlackMessages SET Status='Failed', LastError='channel_not_found' WHERE Id='m3'", True, "a message that could not be delivered")
check(d33, "UPDATE SlackMessages SET Status='Queued', Version=3 WHERE Id='m3'", True, "a failed message queued again by a person")
# events
SE = "INSERT INTO SlackEvents(Id,WorkspaceId,ConnectionId,EventKey,Kind,ActionId,SlackUserId,BodySha256,Status,Outcome,RefusalGuard,RunAsUserId,ReceivedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,'" + NOW + "',?)"
SH = 'a' * 64
check(d33, SE, True, "a verified button press recorded", ('e1', 'wa', 'c1', '1337.42.abc', 'Interaction', 'reos.approval.approve', 'U0ALICE', SH, 'Processed', 'Approved the Release owner seat', None, 'ua', 'acme'))
check(d33, SE, False, "the same Slack id twice on a connection", ('e2', 'wa', 'c1', '1337.42.abc', 'Interaction', 'reos.approval.approve', 'U0ALICE', SH, 'Processed', None, None, 'ua', 'acme'), expect="UNIQUE")
check(d33, SE, True, "a refusal recorded with its reason", ('e2', 'wa', 'c1', '1337.43.abc', 'Interaction', 'reos.approval.approve', 'U0MALLORY', SH, 'Refused', 'Your Slack email matches nobody in ReleaseOS', 'SlackUserNotMapped', None, 'acme'))
check(d33, SE, False, "a refusal with no guard", ('e3', 'wa', 'c1', '1337.44.abc', 'Interaction', None, 'U0MALLORY', SH, 'Refused', 'no', None, None, 'acme'), expect="CHECK")
check(d33, SE, False, "a processed event that names a guard", ('e3', 'wa', 'c1', '1337.44.abc', 'Event', None, None, SH, 'Processed', None, 'X', None, 'acme'), expect="CHECK")
check(d33, SE, False, "a body hash that is not a hash", ('e3', 'wa', 'c1', '1337.44.abc', 'Event', None, None, 'xyz', 'Ignored', None, None, None, 'acme'), expect="CHECK")
check(d33, SE, False, "an event of another workspace on this connection", ('e3', 'wb', 'c1', '1337.44.abc', 'Event', None, None, SH, 'Ignored', None, None, None, 'acme'), expect="belongs to another workspace")
check(d33, SE, False, "an event stamped with another tenant", ('e3', 'wa', 'c1', '1337.44.abc', 'Event', None, None, SH, 'Ignored', None, None, None, 'globex'), expect=TN_INSERT)
check(d33, "UPDATE SlackEvents SET DuplicateCount=1, Version=2 WHERE Id='e1'", True, "a repeat counted")
check(d33, "UPDATE SlackEvents SET WorkspaceId='wb' WHERE Id='e1'", False, "an event moved to another workspace", expect="cannot move to another workspace")
check(d33, "UPDATE SlackEvents SET TenantId='globex' WHERE Id='e1'", False, "an event moved to another tenant", expect=TN_MOVE)
check(d33, "UPDATE SlackEvents SET BodySha256='" + 'b' * 64 + "' WHERE Id='e1'", False, "an event given another body hash", expect="never changes who sent it")
check(d33, "UPDATE SlackEvents SET SlackUserId='U0EVE' WHERE Id='e1'", False, "an event attributed to another Slack user", expect="never changes who sent it")
check(d33, "UPDATE SlackEvents SET Status='Refused', RefusalGuard='X' WHERE Id='e1'", False, "a processed event turned into a refusal afterwards", expect="recorded once")
check(d33, "UPDATE SlackEvents SET RunAsUserId=NULL WHERE Id='e1'", False, "an event stripped of the person it ran as", expect="recorded once")
assert_true(d33.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Slack_%' OR name LIKE 'trg_Ws_Slack%' OR name LIKE 'trg_Tn_Slack%')").fetchone() == (25,), "the Slack tables carry 25 triggers")
# <<< UPGRADE 033 <<<

# >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule. The rule is read-only on gates: an approval is refused unless the gate is Certified (or Waived) right now; decisions are kept; nothing moves workspace or tenant >>>
SECTION = "GitHub deployment protection rule: the App, its rules and the decision record (REOS-171)"
print(SECTION)
d34 = db_fresh()
d34.executescript(f"""
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{NOW}');
INSERT INTO GitHubInstallations(Id,WorkspaceId,InstallationId,AppId,AccountLogin,Status,GrantedPermissions,CreatedByUserId,CreatedAt) VALUES('gi1','default',1001,55,'acme','Active','{{"metadata":"read"}}','rte','{NOW}'),('gi2','w2',1002,55,'acme','Active','{{"metadata":"read"}}','rte','{NOW}');
INSERT INTO GitHubRepositories(Id,WorkspaceId,InstallationRowId,FullName,CreatedByUserId,CreatedAt) VALUES('gr1','default','gi1','acme/shop','rte','{NOW}'),('gr2','w2','gi2','acme/eu','rte','{NOW}'),('gr3','default','gi1','acme/old','rte','{NOW}');
UPDATE GitHubRepositories SET Status='Unlinked' WHERE Id='gr3';
""")
PA = "INSERT INTO GitHubProtectionApps(Id,WorkspaceId,AppId,Status,CredentialsSetAt,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,'rte','" + NOW + "')"
check(d34, PA, True, "a protection App starts Disabled with no credentials", ('pa1', 'default', 777, 'Disabled', None))
assert_true(d34.execute("SELECT Status, CredentialVersion, Version FROM GitHubProtectionApps WHERE Id='pa1'").fetchone() == ('Disabled', 1, 1), "a new App is Disabled (opt-in), at credential version 1")
check(d34, PA, False, "a second live App for the same workspace", ('pa2', 'default', 778, 'Disabled', None), expect="UNIQUE")
check(d34, PA, False, "an Active App with no credentials stored", ('pa2', 'w2', 778, 'Active', None), expect="CHECK")
check(d34, PA, False, "an App id that is not positive", ('pa2', 'w2', 0, 'Disabled', None), expect="CHECK")
check(d34, PA, True, "another workspace with its own App", ('pa2', 'w2', 778, 'Active', NOW))
check(d34, "UPDATE GitHubProtectionApps SET WorkspaceId='w2' WHERE Id='pa1'", False, "an App moved to another workspace", expect="cannot move to another workspace")
check(d34, "UPDATE GitHubProtectionApps SET AppId=999 WHERE Id='pa1'", False, "an App connection pointed at another GitHub App", expect="keeps its GitHub App")
check(d34, "UPDATE GitHubProtectionApps SET Status='Active', CredentialsSetAt='" + NOW + "', CredentialVersion=2, Version=2 WHERE Id='pa1'", True, "an App enabled once its credentials are stored")

PR = "INSERT INTO GitHubProtectionRules(Id,WorkspaceId,AppRowId,RepositoryId,EnvironmentName,GateName,Status,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,'rte','" + NOW + "')"
check(d34, PR, True, "a rule: the production environment of a linked repository waits for the Code Freeze gate", ('pr1', 'default', 'pa1', 'gr1', 'production', 'Code Freeze', 'Active'))
check(d34, PR, False, "the same environment twice, spelled in another case", ('pr2', 'default', 'pa1', 'gr1', 'PRODUCTION', 'Code Freeze', 'Active'), expect="UNIQUE")
check(d34, PR, True, "another environment of the same repository", ('pr2', 'default', 'pa1', 'gr1', 'staging', 'Code Freeze', 'Active'))
check(d34, PR, False, "an environment name with a leading space", ('pr3', 'default', 'pa1', 'gr1', ' qa', 'Code Freeze', 'Active'), expect="CHECK")
check(d34, PR, False, "a blank gate name", ('pr3', 'default', 'pa1', 'gr1', 'qa', '  ', 'Active'), expect="CHECK")
check(d34, PR, False, "a rule of another workspace's App", ('pr3', 'w2', 'pa1', 'gr2', 'qa', 'Code Freeze', 'Active'), expect="App belongs to another workspace")
check(d34, PR, False, "a rule for another workspace's repository", ('pr3', 'default', 'pa1', 'gr2', 'qa', 'Code Freeze', 'Active'), expect="repository belongs to another workspace")
check(d34, PR, False, "a rule for a repository that was unlinked", ('pr3', 'default', 'pa1', 'gr3', 'qa', 'Code Freeze', 'Active'), expect="repository that is linked")
check(d34, "UPDATE GitHubProtectionRules SET EnvironmentName='qa' WHERE Id='pr1'", False, "a rule pointed at another environment", expect="keeps its environment")
check(d34, "UPDATE GitHubProtectionRules SET RepositoryId='gr2' WHERE Id='pr1'", False, "a rule moved to another repository", expect="cannot move to another workspace")
check(d34, "UPDATE GitHubProtectionRules SET WorkspaceId='w2' WHERE Id='pr1'", False, "a rule moved to another workspace", expect="cannot move to another workspace")
check(d34, "UPDATE GitHubProtectionRules SET GateName='Compliance Sign-off', Version=2 WHERE Id='pr2'", True, "a rule given another gate to wait for")
check(d34, "UPDATE GitHubProtectionRules SET Status='Removed', Version=3 WHERE Id='pr2'", True, "a rule removed")
check(d34, "UPDATE GitHubProtectionRules SET Status='Active' WHERE Id='pr2'", False, "a removed rule brought back", expect="removed protection rule is final")
check(d34, PR, True, "the removed environment added again as a new rule", ('pr4', 'default', 'pa1', 'gr1', 'staging', 'Code Freeze', 'Active'))

PD = ("INSERT INTO GitHubProtectionDecisions(Id,WorkspaceId,AppRowId,RuleId,DeliveryId,DeploymentId,RunId,InstallationId,Repository,EnvironmentName,Ref,Sha,ReleaseTrainId,GateId,GateName,GateStatusSeen,State,Reason,Comment,CallbackStatus,CallbackAttempts,LastError,ReceivedAt,DecidedAt,CallbackAt) "
      "VALUES(?,?,?,?,?,?,?,1001,'acme/shop','production','v4.5.0',?,?,?,?,?,?,?,?,?,0,?,'" + NOW + "',?,?)")
SHA = 'a' * 40
HELD = ('d1', 'default', 'pa1', 'pr1', 'del-1', 501, 9001, SHA, 't1', 'g1', 'Code Freeze', 'Pending', 'Held', 'Waiting for the Code Freeze gate (Pending)', None, 'None', None, None, None)
check(d34, PD, True, "a deployment held while its gate is Pending", HELD)
check(d34, PD, False, "the same GitHub delivery twice", ('d2',) + HELD[1:4] + ('del-1', 502) + HELD[6:], expect="UNIQUE")
check(d34, PD, False, "a held deployment with no release found", ('d2', 'default', 'pa1', 'pr1', 'del-2', 502, 9002, SHA, None, None, None, None, 'Held', 'Waiting', None, 'None', None, None, None), expect="CHECK")
check(d34, PD, False, "a held deployment whose gate is already Certified (it would be approved)", ('d2', 'default', 'pa1', 'pr1', 'del-2', 502, 9002, SHA, 't1', 'g1', 'Code Freeze', 'Certified', 'Held', 'Waiting', None, 'None', None, None, None), expect="CHECK")
check(d34, PD, False, "a held deployment that already has a decision time", ('d2', 'default', 'pa1', 'pr1', 'del-2', 502, 9002, SHA, 't1', 'g1', 'Code Freeze', 'Pending', 'Held', 'Waiting', None, 'None', None, NOW, None), expect="CHECK")
check(d34, PD, False, "a rejected deployment with no comment for GitHub", ('d2', 'default', 'pa1', 'pr1', 'del-2', 502, 9002, SHA, 't1', 'g1', 'Code Freeze', 'Failed', 'Rejected', 'The Code Freeze gate failed', None, 'Pending', None, None, NOW), expect="CHECK")
check(d34, PD, True, "a deployment rejected because its gate Failed, answer still to be sent", ('d2', 'default', 'pa1', 'pr1', 'del-2', 502, 9002, SHA, 't1', 'g1', 'Code Freeze', 'Failed', 'Rejected', 'The Code Freeze gate of release R26.10 failed', 'ReleaseOS rejected this deployment: the gate failed. https://reos.example/releases/t1', 'Pending', None, NOW, None))
check(d34, PD, True, "a deployment rejected because no release was found (no gate)", ('d3', 'default', 'pa1', None, 'del-3', 503, 9003, SHA, None, None, None, None, 'Rejected', 'No release lists this ref', 'ReleaseOS rejected this deployment: no release is linked to v9.9.9', 'Pending', None, NOW, None))
check(d34, PD, False, "a rejected answer marked sent with no send time", ('d4', 'default', 'pa1', 'pr1', 'del-4', 504, 9004, SHA, None, None, None, None, 'Rejected', 'No release', 'No release', 'Sent', None, NOW, None), expect="CHECK")
check(d34, PD, False, "a failed answer with no error recorded", ('d4', 'default', 'pa1', 'pr1', 'del-4', 504, 9004, SHA, None, None, None, None, 'Rejected', 'No release', 'No release', 'Failed', None, NOW, None), expect="CHECK")
check(d34, PD, False, "an approval while the gate is still Pending (the rule never certifies and never approves early)", ('d4', 'default', 'pa1', 'pr1', 'del-4', 504, 9004, SHA, 't1', 'g1', 'Code Freeze', 'Certified', 'Approved', 'Certified', 'ok', 'Pending', None, NOW, None), expect="approved only while its gate is Certified or Waived")
check(d34, PD, False, "an approval that claims a gate that is not Certified or Waived", ('d4', 'default', 'pa1', 'pr1', 'del-4', 504, 9004, SHA, 't1', 'g1', 'Code Freeze', 'Pending', 'Approved', 'Certified', 'ok', 'Pending', None, NOW, None), expect="approved only while its gate is Certified or Waived")
check(d34, PD, False, "a decision for a deployment of another workspace's release", ('d4', 'w2', 'pa2', None, 'del-4', 504, 9004, SHA, 't1', 'g1', 'Code Freeze', 'Pending', 'Held', 'Waiting', None, 'None', None, None, None), expect="release belongs to another workspace")
check(d34, PD, False, "a decision of another workspace's App", ('d4', 'w2', 'pa1', None, 'del-4', 504, 9004, SHA, None, None, None, None, 'Rejected', 'No release', 'No release', 'Pending', None, NOW, None), expect="App belongs to another workspace")
check(d34, "UPDATE GitHubProtectionDecisions SET DeliveryId='del-9' WHERE Id='d1'", False, "a decision given another delivery id", expect="never changes what GitHub asked")
check(d34, "UPDATE GitHubProtectionDecisions SET Ref='v9.9.9' WHERE Id='d1'", False, "a decision given another ref", expect="never changes what GitHub asked")
check(d34, "UPDATE GitHubProtectionDecisions SET Sha=NULL WHERE Id='d1'", False, "a decision stripped of its sha", expect="never changes what GitHub asked")
check(d34, "UPDATE GitHubProtectionDecisions SET WorkspaceId='w2' WHERE Id='d1'", False, "a decision moved to another workspace", expect="cannot move to another workspace")
check(d34, "UPDATE GitHubProtectionDecisions SET GateId='g2' WHERE Id='d1'", False, "a held deployment pointed at another gate", expect="keeps the release and gate it waits for")
check(d34, "UPDATE GitHubProtectionDecisions SET Reason='Waiting for the Code Freeze gate (InProgress)', GateStatusSeen='InProgress', LastCheckedAt='" + NOW + "', Version=2 WHERE Id='d1'", True, "a held deployment re-judged: the gate moved to InProgress")
check(d34, "UPDATE GitHubProtectionDecisions SET State='Approved', Comment='ok', DecidedAt='" + NOW + "', GateStatusSeen='Certified', CallbackStatus='Pending', Version=3 WHERE Id='d1'", False, "a held deployment approved while the gate is not Certified", expect="approved only while its gate is Certified or Waived")
d34.execute("UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt=?,CompletedByUserId='rte',LastChangedByUserId='rte' WHERE Id='k1'", (NOW,))
start(d34, 'g1', 'rte')
d34.execute(certify('g1', 'rte'))
assert_true(d34.execute("SELECT Status FROM StageGates WHERE Id='g1'").fetchone() == ('Certified',), "the gate was certified by a person through the lifecycle rules (the protection rule never does this)")
check(d34, "UPDATE GitHubProtectionDecisions SET State='Approved', Comment='ReleaseOS approved: gate Code Freeze is Certified. https://reos.example/releases/t1', DecidedAt='" + NOW + "', GateStatusSeen='Certified', Reason='The Code Freeze gate is Certified', CallbackStatus='Pending', Version=3 WHERE Id='d1'", True, "a held deployment approved once its gate is Certified")
check(d34, "UPDATE GitHubProtectionDecisions SET State='Rejected' WHERE Id='d1'", False, "an approved deployment turned into a rejection", expect="decision that was made is final")
check(d34, "UPDATE GitHubProtectionDecisions SET State='Held', DecidedAt=NULL WHERE Id='d1'", False, "an approved deployment held again", expect="decision that was made is final")
check(d34, "UPDATE GitHubProtectionDecisions SET Reason='something else' WHERE Id='d2'", False, "the reason of a rejection rewritten", expect="decision that was made is final")
check(d34, "UPDATE GitHubProtectionDecisions SET CallbackStatus='Sent', CallbackAttempts=1, CallbackAt='" + NOW + "', Version=4 WHERE Id='d1'", True, "the answer to GitHub recorded as sent")
check(d34, "UPDATE GitHubProtectionDecisions SET CallbackStatus='Failed', CallbackAttempts=1, LastError='GitHub answered 422' WHERE Id='d2'", True, "an answer GitHub did not accept recorded")
check(d34, "DELETE FROM GitHubProtectionDecisions WHERE Id='d1'", False, "a decision deleted", expect="never deleted")
check(d34, PD, True, "a held deployment that GitHub stopped waiting for is Expired (no answer to send)", ('d5', 'default', 'pa1', 'pr1', 'del-5', 505, 9005, SHA, 't1', 'g2', 'Compliance Sign-off', 'InProgress', 'Held', 'Waiting for the gate', None, 'None', None, None, None))
check(d34, "UPDATE GitHubProtectionDecisions SET State='Expired', DecidedAt='" + NOW + "', Reason='GitHub stopped waiting after 30 days', Version=2 WHERE Id='d5'", True, "a held deployment expired")
check(d34, "UPDATE GitHubProtectionDecisions SET State='Held', DecidedAt=NULL WHERE Id='d5'", False, "an expired deployment held again", expect="decision that was made is final")
check(d34, "UPDATE GitHubProtectionApps SET Status='Disabled', Version=3 WHERE Id='pa1'", True, "an App disabled")
check(d34, PD, False, "a decision recorded for a disabled App", ('d6', 'default', 'pa1', 'pr1', 'del-6', 506, 9006, SHA, None, None, None, None, 'Rejected', 'x', 'x', 'Pending', None, NOW, None), expect="decides nothing")
check(d34, "UPDATE GitHubProtectionApps SET Status='Revoked', Version=4 WHERE Id='pa1'", True, "an App revoked")
check(d34, "UPDATE GitHubProtectionApps SET Status='Active' WHERE Id='pa1'", False, "a revoked App brought back", expect="revoked protection App is final")
check(d34, PA, True, "the GitHub App of a revoked connection can be connected again as a new connection", ('pa3', 'default', 777, 'Disabled', None))
check(d34, PR, False, "a rule added for an App that was revoked", ('pr5', 'default', 'pa1', 'gr1', 'qa', 'Code Freeze', 'Active'), expect="not revoked")
assert_true(d34.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_GitHubProtection_%' OR name LIKE 'trg_Ws_GitHubProtection%' OR name LIKE 'trg_Tn_GitHubProtection%')").fetchone() == (23,), "the protection tables carry 23 triggers")
# <<< UPGRADE 034 <<<

# >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing. One live subscription per tenant; canceled and paid are final; what was sold never changes; a provider event is recorded once; nothing is deleted; nothing crosses a tenant >>>
SECTION = "Plans, entitlements and billing: subscriptions, add-ons, invoices and provider events (REOS-203)"
print(SECTION)
d35 = db_fresh()
d35.executescript(f"""
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}'),('globex','Globex','globex','{NOW}');
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{NOW}','acme'),('wg','Globex','globex','{NOW}','globex');
INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme'),('ug','g@globex.example','Globex RTE','RTE','globex');
""")
TS = "INSERT INTO TenantSubscriptions(Id,PlanKey,Status,TrialEndsAt,GraceEndsAt,CanceledAt,PendingPlanKey,PendingChangeAt,PeriodEndsAt,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?)"
check(d35, TS, True, "a trial subscription for Acme", ('s1', 'team', 'Trialing', '2026-12-19T00:00:00Z', None, None, None, None, None, NOW, 'acme'))
assert_true(d35.execute("SELECT BillingInterval, ExtraBuilderSeats, ProviderKey, Version FROM TenantSubscriptions WHERE Id='s1'").fetchone() == ('Annual', 0, 'sandbox', 1), "a subscription starts Annual, with no extra seats, on the sandbox provider, at version 1")
check(d35, TS, False, "a second live subscription for Acme", ('s2', 'business', 'Active', None, None, None, None, None, None, NOW, 'acme'), expect="UNIQUE")
check(d35, TS, False, "a trial with no end", ('s2', 'team', 'Trialing', None, None, None, None, None, None, NOW, 'globex'), expect="CHECK")
check(d35, TS, False, "a past-due subscription with no grace end", ('s2', 'team', 'PastDue', None, None, None, None, None, None, NOW, 'globex'), expect="CHECK")
check(d35, TS, False, "a canceled subscription with no cancel time", ('s2', 'team', 'Canceled', None, None, None, None, None, None, NOW, 'globex'), expect="CHECK")
check(d35, TS, False, "a scheduled downgrade with no date", ('s2', 'business', 'Active', None, None, None, 'team', None, None, NOW, 'globex'), expect="CHECK")
check(d35, TS, False, "a plan key that is not a key", ('s2', 'Team Plan', 'Active', None, None, None, None, None, None, NOW, 'globex'), expect="CHECK")
check(d35, TS, False, "a subscription of a tenant that does not exist", ('s2', 'team', 'Active', None, None, None, None, None, None, NOW, 'initech'), expect="existing tenant")
check(d35, TS, True, "an active subscription for Globex", ('s3', 'business', 'Active', None, None, None, None, None, '2027-12-05T00:00:00Z', NOW, 'globex'))
check(d35, "UPDATE TenantSubscriptions SET TenantId='globex' WHERE Id='s1'", False, "a subscription moved to another tenant", expect=TN_MOVE)
check(d35, "UPDATE TenantSubscriptions SET Status='PastDue', GraceEndsAt='2026-12-12T00:00:00Z', Version=2 WHERE Id='s3'", True, "a payment failure puts a subscription past due with its grace end")
check(d35, "UPDATE TenantSubscriptions SET Status='Canceled', CanceledAt=? WHERE Id='s3'", True, "a subscription canceled", (NOW,))
check(d35, "UPDATE TenantSubscriptions SET Status='Active', CanceledAt=NULL WHERE Id='s3'", False, "a canceled subscription brought back", expect="canceled subscription is final")
check(d35, TS, True, "Globex subscribes again after canceling (a new subscription)", ('s4', 'team', 'Active', None, None, None, None, None, None, NOW, 'globex'))
check(d35, "DELETE FROM TenantSubscriptions WHERE Id='s3'", False, "a subscription deleted", expect="kept for the record")
AO = "INSERT INTO TenantAddOns(Id,SubscriptionId,ModuleKey,AddedAt,TenantId) VALUES(?,?,?,?,?)"
check(d35, AO, True, "the CAB add-on on Acme's subscription", ('a1', 's1', 'cab', NOW, 'acme'))
check(d35, AO, False, "the same add-on twice at once", ('a2', 's1', 'cab', NOW, 'acme'), expect="UNIQUE")
check(d35, AO, False, "an add-on stamped with another tenant than its subscription", ('a2', 's1', 'ai', NOW, 'globex'), expect="subscription belongs to another tenant")
check(d35, AO, False, "an add-on on a canceled subscription", ('a2', 's3', 'ai', NOW, 'globex'), expect="canceled subscription cannot take an add-on")
check(d35, AO, False, "an add-on of a tenant that does not exist", ('a2', 's1', 'ai', NOW, 'initech'), expect="existing tenant")
check(d35, AO, False, "an add-on named like a sentence", ('a2', 's1', 'The AI module', NOW, 'acme'), expect="CHECK")
check(d35, "UPDATE TenantAddOns SET TenantId='globex' WHERE Id='a1'", False, "an add-on moved to another tenant", expect=TN_MOVE)
check(d35, "UPDATE TenantAddOns SET ModuleKey='ai' WHERE Id='a1'", False, "an add-on turned into another module", expect="keeps its subscription and its module")
check(d35, "UPDATE TenantAddOns SET SubscriptionId='s4' WHERE Id='a1'", False, "an add-on handed to another subscription", expect="keeps its subscription and its module")
check(d35, "UPDATE TenantAddOns SET Status='Canceled', CanceledAt=?, Version=2 WHERE Id='a1'", True, "an add-on canceled", (NOW,))
check(d35, "UPDATE TenantAddOns SET Status='Active', CanceledAt=NULL WHERE Id='a1'", False, "a canceled add-on brought back", expect="canceled add-on is final")
check(d35, AO, True, "the add-on added again after it was canceled (a new add-on)", ('a3', 's1', 'cab', NOW, 'acme'))
check(d35, "DELETE FROM TenantAddOns WHERE Id='a3'", False, "an add-on deleted", expect="kept for the record")
BI = "INSERT INTO BillingInvoices(Id,SubscriptionId,ProviderInvoiceRef,Kind,ItemKey,TargetWorkspaceId,Description,AmountCents,Currency,Status,IssuedAt,PaidAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)"
check(d35, BI, True, "a plan invoice", ('i1', 's1', 'in_1', 'Plan', 'team', None, 'Team, annual', 480000, 'USD', 'Open', NOW, None, 'acme'))
check(d35, BI, False, "the same provider invoice twice", ('i2', 's1', 'in_1', 'Plan', 'team', None, 'Team, annual', 480000, 'USD', 'Open', NOW, None, 'acme'), expect="UNIQUE")
check(d35, BI, True, "a credit pack invoice for a workspace of the tenant", ('i2', 's1', 'in_2', 'CreditPack', 'pack-small', 'wa', 'AI credits, small pack', 5000, 'USD', 'Open', NOW, None, 'acme'))
check(d35, BI, False, "a credit pack for another tenant's workspace", ('i3', 's1', 'in_3', 'CreditPack', 'pack-small', 'wg', 'AI credits, small pack', 5000, 'USD', 'Open', NOW, None, 'acme'), expect="workspace of the subscribing tenant")
check(d35, BI, False, "a credit pack with no workspace", ('i3', 's1', 'in_3', 'CreditPack', 'pack-small', None, 'AI credits, small pack', 5000, 'USD', 'Open', NOW, None, 'acme'), expect="CHECK")
check(d35, BI, False, "a plan invoice naming a workspace", ('i3', 's1', 'in_3', 'Plan', 'team', 'wa', 'Team, annual', 480000, 'USD', 'Open', NOW, None, 'acme'), expect="CHECK")
check(d35, BI, False, "an invoice stamped with another tenant than its subscription", ('i3', 's1', 'in_3', 'Plan', 'team', None, 'Team, annual', 480000, 'USD', 'Open', NOW, None, 'globex'), expect="subscription belongs to another tenant")
check(d35, BI, False, "an invoice of a tenant that does not exist", ('i3', 's1', 'in_3', 'Plan', 'team', None, 'Team, annual', 1, 'USD', 'Open', NOW, None, 'initech'), expect="existing tenant")
check(d35, BI, False, "an invoice with a negative amount", ('i3', 's1', 'in_3', 'Plan', 'team', None, 'Team, annual', -1, 'USD', 'Open', NOW, None, 'acme'), expect="CHECK")
check(d35, BI, False, "an invoice in a currency that is not three capitals", ('i3', 's1', 'in_3', 'Plan', 'team', None, 'Team, annual', 1, 'usd', 'Open', NOW, None, 'acme'), expect="CHECK")
check(d35, BI, False, "a paid invoice with no payment time", ('i3', 's1', 'in_3', 'Plan', 'team', None, 'Team, annual', 1, 'USD', 'Paid', NOW, None, 'acme'), expect="CHECK")
check(d35, "UPDATE BillingInvoices SET TenantId='globex' WHERE Id='i1'", False, "an invoice moved to another tenant", expect=TN_MOVE)
check(d35, "UPDATE BillingInvoices SET AmountCents=1 WHERE Id='i1'", False, "an invoice repriced after it was issued", expect="never change after it is issued")
check(d35, "UPDATE BillingInvoices SET TargetWorkspaceId='default' WHERE Id='i2'", False, "a credit pack invoice pointed at another workspace", expect="never change after it is issued")
check(d35, "UPDATE BillingInvoices SET Status='Failed', Version=2 WHERE Id='i1'", True, "an invoice whose payment failed")
check(d35, "UPDATE BillingInvoices SET Status='Paid', PaidAt=?, Version=3 WHERE Id='i1'", True, "the same invoice paid after a retry", (NOW,))
check(d35, "UPDATE BillingInvoices SET Status='Void', PaidAt=NULL WHERE Id='i1'", False, "a paid invoice voided", expect="paid invoice is final")
check(d35, "DELETE FROM BillingInvoices WHERE Id='i1'", False, "an invoice deleted", expect="kept for the record")
BE = "INSERT INTO BillingEvents(Id,SubscriptionId,ProviderKey,EventId,EventType,BodySha256,Status,Outcome,ReceivedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?)"
H35 = 'c' * 64
check(d35, BE, True, "a verified provider event recorded", ('e1', 's1', 'sandbox', 'evt_1', 'invoice.paid', H35, 'Applied', 'Invoice in_1 paid', NOW, 'acme'))
check(d35, BE, False, "the same provider event twice", ('e2', 's1', 'sandbox', 'evt_1', 'invoice.paid', H35, 'Applied', None, NOW, 'acme'), expect="UNIQUE")
check(d35, BE, True, "the same event id from another provider", ('e2', 's1', 'other-provider', 'evt_1', 'invoice.paid', H35, 'Applied', None, NOW, 'acme'))
check(d35, BE, True, "a refused event that named nothing of the tenant's", ('e3', None, 'sandbox', 'evt_2', 'invoice.paid', H35, 'Refused', 'No such subscription', NOW, 'acme'))
check(d35, BE, False, "an event of a tenant that does not exist", ('e4', None, 'sandbox', 'evt_3', 'invoice.paid', H35, 'Applied', None, NOW, 'initech'), expect="existing tenant")
check(d35, BE, False, "a refusal with no reason", ('e4', None, 'sandbox', 'evt_3', 'invoice.paid', H35, 'Refused', None, NOW, 'acme'), expect="CHECK")
check(d35, BE, False, "an event with a body that is not a SHA-256", ('e4', 's1', 'sandbox', 'evt_3', 'invoice.paid', 'xyz', 'Applied', None, NOW, 'acme'), expect="CHECK")
check(d35, BE, False, "an event stamped with another tenant than its subscription", ('e4', 's1', 'sandbox', 'evt_3', 'invoice.paid', H35, 'Applied', None, NOW, 'globex'), expect="subscription belongs to another tenant")
check(d35, "UPDATE BillingEvents SET TenantId='globex' WHERE Id='e1'", False, "a billing event moved to another tenant", expect=TN_MOVE)
check(d35, "UPDATE BillingEvents SET Status='Ignored' WHERE Id='e1'", False, "an event outcome edited afterwards", expect="recorded billing event never changes")
check(d35, "DELETE FROM BillingEvents WHERE Id='e1'", False, "an event deleted", expect="kept for the record")
assert_true(d35.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Bill_%' OR name LIKE 'trg_Tn_TenantSubscriptions%' OR name LIKE 'trg_Tn_TenantAddOns%' OR name LIKE 'trg_Tn_BillingInvoices%' OR name LIKE 'trg_Tn_BillingEvents%')").fetchone() == (21,), "the billing tables carry 21 triggers")
# <<< UPGRADE 035 <<<

# >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding. A deletion needs a recorded request, the retention period and no legal hold; audit data is kept; finished things are final; a certificate only for a deleted offboarding; nothing is deleted; nothing crosses a tenant >>>
SECTION = "Tenant export, deletion and offboarding: offboardings, checklist, exports, legal holds, deletion certificates (REOS-205)"
print("\n" + SECTION)
d36 = db_fresh()
d36.executescript(f"""
INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{NOW}'),('globex','Globex','globex','{NOW}');
""")
OB = "INSERT INTO TenantOffboardings(Id,Status,Region,RetentionDays,BackupWindowDays,AuditRetentionYears,RequestedByUserId,RequestedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?)"
check(d36, OB, True, "an offboarding opened for Acme", ('o1', 'Open', 'eu', 30, 35, 7, 'u1', NOW, 'acme'))
assert_true(d36.execute("SELECT ExportWaived, Version, DeletedAt, AuditPurgedAt FROM TenantOffboardings WHERE Id='o1'").fetchone() == (0, 1, None, None), "an offboarding starts with no waiver, at version 1, nothing deleted")
check(d36, OB, False, "a second live offboarding for Acme", ('o2', 'Open', 'eu', 30, 35, 7, 'u1', NOW, 'acme'), expect="UNIQUE")
check(d36, OB, False, "the default tenant offboarded", ('o2', 'Open', 'us', 30, 35, 7, 'u1', NOW, 'default'), expect="default tenant cannot be offboarded")
check(d36, OB, False, "an offboarding of a tenant that does not exist", ('o2', 'Open', 'us', 30, 35, 7, 'u1', NOW, 'initech'), expect="existing tenant")
check(d36, OB, False, "a region that is not a name", ('o2', 'Open', 'EU West', 30, 35, 7, 'u1', NOW, 'globex'), expect="CHECK")
check(d36, OB, False, "a negative retention period", ('o2', 'Open', 'eu', -1, 35, 7, 'u1', NOW, 'globex'), expect="CHECK")
check(d36, OB, False, "a backup window of zero days", ('o2', 'Open', 'eu', 30, 0, 7, 'u1', NOW, 'globex'), expect="CHECK")
check(d36, OB, False, "a recorded request that names no one", ('o2', 'DeletionRequested', 'eu', 30, 35, 7, 'u1', NOW, 'globex'), expect="CHECK")
check(d36, OB, False, "a deleted offboarding with no deletion time", ('o2', 'Deleted', 'eu', 30, 35, 7, 'u1', NOW, 'globex'), expect="CHECK")
check(d36, "UPDATE TenantOffboardings SET TenantId='globex' WHERE Id='o1'", False, "an offboarding moved to another tenant", expect=TN_MOVE)
check(d36, "UPDATE TenantOffboardings SET Status='Deleted', DeletedAt='2026-10-21T00:00:00Z', BackupsExpireAt='2026-11-25T00:00:00Z', AuditRetainUntil='2033-10-21T00:00:00Z' WHERE Id='o1'", False, "a deletion with no recorded request", expect="needs a recorded request")
check(d36, "UPDATE TenantOffboardings SET RetentionDays=0 WHERE Id='o1'", False, "the retention period shortened afterwards", expect="never change")
REQ = "UPDATE TenantOffboardings SET Status='DeletionRequested', DeletionRequestedAt=?, DeletionRequestedByUserId='u1', DeletionConfirmation='acme', DeleteNotBefore=?, Version=2 WHERE Id='o1'"
check(d36, REQ, True, "a deletion request recorded with its typed confirmation and the earliest date", ('2026-10-20T14:00:00Z', '2026-11-19T14:00:00Z'))
check(d36, "UPDATE TenantOffboardings SET DeleteNotBefore='2026-10-21T00:00:00Z' WHERE Id='o1'", False, "the earliest date of a recorded request moved earlier", expect="never change")
check(d36, "UPDATE TenantOffboardings SET DeletionConfirmation='other' WHERE Id='o1'", False, "the typed confirmation edited", expect="never change")
DEL = "UPDATE TenantOffboardings SET Status='Deleted', DeletedAt=?, BackupsExpireAt='2026-12-30T00:00:00Z', AuditRetainUntil='2033-11-19T00:00:00Z', Version=3 WHERE Id='o1'"
check(d36, DEL, False, "a deletion before the retention period has passed", ('2026-11-19T13:59:59Z',), expect="before its retention period")
d36.execute("INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES('h1','All','CASE-1','Litigation hold',?,?,'acme')", ('op', NOW))
check(d36, DEL, False, "a deletion under a legal hold on everything", ('2026-11-19T14:00:00Z',), expect="legal hold applies")
d36.execute("UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op' WHERE Id='h1'", (NOW,))
d36.execute("INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES('h2','Audit','CASE-2','Audit rows are evidence',?,?,'acme')", ('op', NOW))
check(d36, DEL, True, "a deletion on the earliest date, with only an audit hold in place (that holds back the audit rows, not the deletion)", ('2026-11-19T14:00:00Z',))
check(d36, "UPDATE TenantOffboardings SET Status='Open' WHERE Id='o1'", False, "a deleted offboarding reopened", expect="deleted or canceled offboarding is final")
check(d36, "UPDATE TenantOffboardings SET Status='Canceled', CanceledAt=? WHERE Id='o1'", False, "a deleted offboarding canceled", (NOW,), expect="deleted or canceled offboarding is final")
check(d36, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-19T00:00:00Z' WHERE Id='o1'", False, "audit data purged while a legal hold applies", expect="under a legal hold is kept")
d36.execute("UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op' WHERE Id='h2'", (NOW,))
check(d36, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-18T23:59:59Z' WHERE Id='o1'", False, "audit data purged before its retention ends", expect="kept until its retention period ends")
check(d36, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-19T00:00:00Z' WHERE Id='o1'", True, "audit data purged when its retention has ended and no hold applies")
check(d36, "UPDATE TenantOffboardings SET AuditPurgedAt='2034-01-01T00:00:00Z' WHERE Id='o1'", False, "the audit purge time changed afterwards", expect="recorded once")
check(d36, OB, True, "Acme opens a new offboarding after the first is final", ('o3', 'Open', 'eu', 30, 35, 7, 'u1', NOW, 'acme'))
check(d36, "UPDATE TenantOffboardings SET Status='Canceled', CanceledAt=?, CanceledByUserId='u1' WHERE Id='o3'", True, "an open offboarding canceled", (NOW,))
check(d36, "UPDATE TenantOffboardings SET Status='Open', CanceledAt=NULL WHERE Id='o3'", False, "a canceled offboarding reopened", expect="deleted or canceled offboarding is final")
check(d36, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-19T00:00:00Z' WHERE Id='o3'", False, "audit purge recorded on an offboarding that never deleted anything", expect="kept until its retention period ends")
check(d36, "DELETE FROM TenantOffboardings WHERE Id='o3'", False, "an offboarding deleted", expect="kept for the record")
CK = "INSERT INTO OffboardingChecklistItems(Id,OffboardingId,ItemKey,TenantId) VALUES(?,?,?,?)"
check(d36, CK, True, "a checklist step for Acme's offboarding", ('c1', 'o1', 'export-complete', 'acme'))
check(d36, CK, False, "the same step twice", ('c2', 'o1', 'export-complete', 'acme'), expect="UNIQUE")
check(d36, CK, False, "a step with a key that is not on the checklist", ('c2', 'o1', 'wipe-disks', 'acme'), expect="CHECK")
check(d36, CK, False, "a step stamped with another tenant than its offboarding", ('c2', 'o1', 'billing-settled', 'globex'), expect="offboarding belongs to another tenant")
check(d36, CK, False, "a step of a tenant that does not exist", ('c2', 'o1', 'billing-settled', 'initech'), expect="existing tenant")
check(d36, "UPDATE OffboardingChecklistItems SET TenantId='globex' WHERE Id='c1'", False, "a step moved to another tenant", expect=TN_MOVE)
check(d36, "UPDATE OffboardingChecklistItems SET Status='Done' WHERE Id='c1'", False, "a step done with no completion time", expect="CHECK")
check(d36, "UPDATE OffboardingChecklistItems SET Status='Done', CompletedAt=?, Version=2 WHERE Id='c1'", True, "a step completed", (NOW,))
check(d36, "UPDATE OffboardingChecklistItems SET Status='Pending', CompletedAt=NULL WHERE Id='c1'", False, "a completed step taken back", expect="stays completed")
check(d36, "UPDATE OffboardingChecklistItems SET ItemKey='billing-settled' WHERE Id='c1'", False, "a step turned into another step", expect="keeps its offboarding and its key")
check(d36, "DELETE FROM OffboardingChecklistItems WHERE Id='c1'", False, "a step deleted", expect="kept for the record")
EX = "INSERT INTO TenantExports(Id,OffboardingId,Status,Region,RequestedByUserId,RequestedAt,TenantId) VALUES(?,?,?,?,?,?,?)"
check(d36, EX, True, "an export queued for Acme's offboarding", ('x1', 'o1', 'Queued', 'eu', 'u1', NOW, 'acme'))
check(d36, EX, True, "a standalone export (no offboarding)", ('x2', None, 'Queued', 'eu', 'u1', NOW, 'acme'))
check(d36, EX, False, "an export stamped with another tenant than its offboarding", ('x3', 'o1', 'Queued', 'eu', 'u1', NOW, 'globex'), expect="offboarding belongs to another tenant")
check(d36, EX, False, "an export of a tenant that does not exist", ('x3', None, 'Queued', 'eu', 'u1', NOW, 'initech'), expect="existing tenant")
check(d36, EX, False, "an export in a state that does not exist", ('x3', None, 'Finished', 'eu', 'u1', NOW, 'acme'), expect="CHECK")
check(d36, "UPDATE TenantExports SET TenantId='globex' WHERE Id='x1'", False, "an export moved to another tenant", expect=TN_MOVE)
check(d36, "UPDATE TenantExports SET Status='Done', CompletedAt=? WHERE Id='x1'", False, "an export done with no checksums", (NOW,), expect="CHECK")
H36 = 'a' * 64
DONE = f"UPDATE TenantExports SET Status='Done', ArchiveSha256='{H36}', ManifestSha256='{H36}', DataSha256='{H36}', CompletedAt=?, ExpiresAt=? WHERE Id='x1'"
check(d36, DONE, True, "an export done with its archive, manifest and data checksums", (NOW, '2026-11-20T14:00:00Z'))
check(d36, "UPDATE TenantExports SET DataSha256=? WHERE Id='x1'", False, "a completed export's data checksum changed", ('b' * 64,), expect="keeps its checksums")
check(d36, "UPDATE TenantExports SET ArchiveSha256='xyz' WHERE Id='x2'", False, "an archive checksum that is not a SHA-256", expect="CHECK")
check(d36, "UPDATE TenantExports SET VerifiedAt=? WHERE Id='x1'", False, "a verification with no outcome", (NOW,), expect="CHECK")
check(d36, "UPDATE TenantExports SET VerifiedAt=?, VerifyOutcome='Import into a clean instance reproduced 4821 rows; data checksum matches', VerifiedByUserId='u1' WHERE Id='x1'", True, "a verification recorded", (NOW,))
check(d36, "UPDATE TenantExports SET VerifyOutcome='fine' WHERE Id='x1'", False, "a recorded verification edited", expect="recorded once")
check(d36, "UPDATE TenantExports SET Status='Running' WHERE Id='x1'", False, "a completed export run again", expect="finished export is final")
check(d36, "UPDATE TenantExports SET Status='Expired', ExpiredAt=?, StoragePath=NULL WHERE Id='x1'", True, "a completed export expires when its download window ends", (NOW,))
check(d36, "UPDATE TenantExports SET Status='Done' WHERE Id='x1'", False, "an expired export brought back", expect="finished export is final")
check(d36, "UPDATE TenantExports SET Status='Failed', Error='the disk was full' WHERE Id='x2'", True, "a queued export fails")
check(d36, "UPDATE TenantExports SET Status='Queued' WHERE Id='x2'", False, "a failed export queued again", expect="finished export is final")
check(d36, "UPDATE TenantExports SET OffboardingId=NULL WHERE Id='x1'", False, "an export detached from its offboarding", expect="keeps its offboarding")
check(d36, "UPDATE TenantExports SET Region='us' WHERE Id='x1'", False, "an export moved to another region", expect="keeps its offboarding, its requester and its region")
check(d36, "DELETE FROM TenantExports WHERE Id='x1'", False, "an export record deleted", expect="kept for the record")
LH = "INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES(?,?,?,?,?,?,?)"
check(d36, LH, True, "a legal hold on the audit data", ('h3', 'Audit', 'CASE-3', 'Regulator inquiry', 'op', NOW, 'acme'))
check(d36, LH, False, "a hold with a scope that does not exist", ('h4', 'Some', 'CASE-4', 'x', 'op', NOW, 'acme'), expect="CHECK")
check(d36, LH, False, "a hold with no reference", ('h4', 'All', ' ', 'x', 'op', NOW, 'acme'), expect="CHECK")
check(d36, LH, False, "a hold with no reason", ('h4', 'All', 'CASE-4', '', 'op', NOW, 'acme'), expect="CHECK")
check(d36, LH, False, "a hold of a tenant that does not exist", ('h4', 'All', 'CASE-4', 'x', 'op', NOW, 'initech'), expect="existing tenant")
check(d36, "UPDATE TenantLegalHolds SET TenantId='globex' WHERE Id='h3'", False, "a hold moved to another tenant", expect=TN_MOVE)
check(d36, "UPDATE TenantLegalHolds SET Scope='All' WHERE Id='h3'", False, "a hold widened afterwards", expect="never change")
check(d36, "UPDATE TenantLegalHolds SET Status='Released' WHERE Id='h3'", False, "a hold released with no release time", expect="CHECK")
check(d36, "UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op', Version=2 WHERE Id='h3'", True, "a hold released", (NOW,))
check(d36, "UPDATE TenantLegalHolds SET Status='Active', ReleasedAt=NULL WHERE Id='h3'", False, "a released hold brought back", expect="released legal hold is final")
check(d36, "DELETE FROM TenantLegalHolds WHERE Id='h3'", False, "a hold deleted", expect="kept for the record")
CERT = ("INSERT INTO TenantDeletionCertificates(Id,OffboardingId,TenantSlug,TenantName,Region,DeletionRequestedAt,DeletionRequestedByUserId,DeleteNotBefore,DeletedAt,TablesPurged,RowsPurged,FilesPurged,RowsRetained,RetainedSummary,"
        "ExportId,ExportManifestSha256,BackupsExpireAt,AuditRetainUntil,ContentSha256,IssuedAt,TenantId) VALUES(?,?,'acme','Acme','eu','2026-10-20T14:00:00Z','u1','2026-11-19T14:00:00Z',?,120,4821,12,310,?,?,?,'2026-12-30T00:00:00Z','2033-11-19T00:00:00Z',?,?,?)")
RS = '[{"table":"AuditEvents","rows":310,"reason":"retention policy","until":"2033-11-19T00:00:00Z"}]'
check(d36, CERT, True, "a certificate for the deleted offboarding", ('k1', 'o1', '2026-11-19T14:00:00Z', RS, 'x1', H36, H36, '2026-11-19T14:05:00Z', 'acme'))
check(d36, CERT, False, "a second certificate for the same offboarding", ('k2', 'o1', '2026-11-19T14:00:00Z', RS, 'x1', H36, H36, '2026-11-19T14:05:00Z', 'acme'), expect="UNIQUE")
check(d36, CERT, False, "a certificate for an offboarding that was never deleted", ('k2', 'o3', '2026-11-19T14:00:00Z', RS, 'x1', H36, H36, '2026-11-19T14:05:00Z', 'acme'), expect="only for a deleted offboarding")
check(d36, CERT, False, "a certificate stamped with another tenant", ('k2', 'o1', '2026-11-19T14:00:00Z', RS, 'x1', H36, H36, '2026-11-19T14:05:00Z', 'globex'), expect="only for a deleted offboarding")
check(d36, CERT, False, "a certificate of a tenant that does not exist", ('k2', 'o1', '2026-11-19T14:00:00Z', RS, 'x1', H36, H36, '2026-11-19T14:05:00Z', 'initech'), expect="existing tenant")
check(d36, CERT, False, "a certificate whose summary is not JSON", ('k2', 'o1', '2026-11-19T14:00:00Z', 'not json', 'x1', H36, H36, '2026-11-19T14:05:00Z', 'acme'), expect="CHECK")
check(d36, CERT, False, "a certificate whose content hash is not a SHA-256", ('k2', 'o1', '2026-11-19T14:00:00Z', RS, 'x1', H36, 'zz', '2026-11-19T14:05:00Z', 'acme'), expect="CHECK")
check(d36, "UPDATE TenantDeletionCertificates SET RowsPurged=1 WHERE Id='k1'", False, "a certificate edited", expect="never changes")
check(d36, "UPDATE TenantDeletionCertificates SET TenantId='globex' WHERE Id='k1'", False, "a certificate moved to another tenant", expect=TN_MOVE)
check(d36, "DELETE FROM TenantDeletionCertificates WHERE Id='k1'", False, "a certificate deleted", expect="kept for the record")
d36.executescript(f"""
INSERT INTO TenantOffboardings(Id,Status,Region,RetentionDays,BackupWindowDays,AuditRetentionYears,RequestedByUserId,RequestedAt,DeletionRequestedAt,DeletionRequestedByUserId,DeletionConfirmation,DeleteNotBefore,TenantId)
  VALUES('o4','DeletionRequested','us',30,35,7,'u1','{NOW}','2026-10-20T14:00:00Z','u1','globex','2026-11-19T14:00:00Z','globex');
""")
check(d36, "UPDATE TenantOffboardings SET Status='Deleted', DeletedAt='2026-11-19T14:00:00Z', BackupsExpireAt='2026-12-24T00:00:00Z', AuditRetainUntil='2033-11-19T00:00:00Z' WHERE Id='o4'", True, "Globex's request is deleted on its earliest date")
check(d36, "INSERT INTO TenantDeletionCertificates(Id,OffboardingId,TenantSlug,TenantName,Region,DeletionRequestedAt,DeletionRequestedByUserId,DeleteNotBefore,DeletedAt,TablesPurged,RowsPurged,FilesPurged,RowsRetained,RetainedSummary,BackupsExpireAt,AuditRetainUntil,ContentSha256,IssuedAt,TenantId) "
      "VALUES('k3','o4','globex','Globex','us','2026-10-20T14:00:00Z','u1','2026-11-19T14:00:00Z','2026-11-19T14:00:00Z',1,1,0,0,'[]','2026-12-24T00:00:00Z','2033-11-19T00:00:00Z',?,'2026-11-19T13:59:59Z','globex')", False, "a certificate dated before the retention period ended", (H36,), expect="before the retention period ended")
assert_true(d36.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Off_%' OR name LIKE 'trg_Tn_TenantOffboardings%' OR name LIKE 'trg_Tn_OffboardingChecklistItems%' OR name LIKE 'trg_Tn_TenantExports%' OR name LIKE 'trg_Tn_TenantLegalHolds%' OR name LIKE 'trg_Tn_TenantDeletionCertificates%')").fetchone() == (34,), "the offboarding tables carry 34 triggers")
# <<< UPGRADE 036 <<<

# >>> UPGRADE 037 (REOS-221): tenant region (Tenants.Region) is 'us' or 'eu' and never changes >>>
d37 = db_fresh()
TN37 = "INSERT INTO Tenants(Id,Name,Slug,CreatedAt,Region) VALUES(?,?,?,?,?)"
check(d37, TN37, True, "a tenant created in the EU", ('eu1', 'Eu One', 'eu-one', NOW, 'eu'))
check(d37, TN37, True, "a tenant created in the US", ('us1', 'Us One', 'us-one', NOW, 'us'))
check(d37, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('nr','No Region','no-region',?)", True, "a tenant with no region takes 'us'", (NOW,))
assert_true(d37.execute("SELECT Region FROM Tenants WHERE Id IN ('nr','default') GROUP BY Region").fetchall() == [('us',)], "the default tenant and an unpinned tenant are in 'us'")
check(d37, TN37, False, "a region that is neither us nor eu", ('ap1', 'Ap One', 'ap-one', NOW, 'apac'), expect="CHECK")
check(d37, TN37, False, "a region in capitals", ('ap2', 'Ap Two', 'ap-two', NOW, 'EU'), expect="CHECK")
check(d37, TN37, False, "an empty region", ('ap3', 'Ap Three', 'ap-three', NOW, ''), expect="CHECK")
check(d37, "UPDATE Tenants SET Region='us' WHERE Id='eu1'", False, "an EU tenant moved to the US", expect="fixed at creation")
check(d37, "UPDATE Tenants SET Region='eu' WHERE Id='us1'", False, "a US tenant moved to the EU", expect="fixed at creation")
check(d37, "UPDATE Tenants SET Region='eu' WHERE Id='default'", False, "the default tenant moved to the EU", expect="fixed at creation")
check(d37, "UPDATE Tenants SET Region='eu' WHERE Id='eu1'", True, "writing the same region back")
check(d37, "UPDATE Tenants SET Name='Eu Renamed', Version=2 WHERE Id='eu1'", True, "renaming a tenant still works")
assert_true(d37.execute("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name='trg_Tenant_RegionFixed'").fetchone() == (1,), "the region rule is one trigger")
# <<< UPGRADE 037 <<<

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
