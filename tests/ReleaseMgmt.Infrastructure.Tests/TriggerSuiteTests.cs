using System.Text.Json;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// Port of tests/reference/test_schema.py: the same cases, same order, same expected messages, run against the
/// EF-migrated database (not schema.sql directly). The Python oracle stays and must keep passing.
/// Sections that share a database in the oracle share one in-order scenario here.
/// </summary>
public sealed class TriggerSuiteFixture : IDisposable
{
    public string Dir { get; } = Directory.CreateTempSubdirectory("reos-trg-").FullName;
    private readonly string _template;   // REOS-225: a file on SQLite, a database name on Postgres (TestDb)
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _cases = [];
    private int _n;

    public const string Now = "2026-10-20T14:00:00Z";

    public TriggerSuiteFixture()
    {
        _template = TestDb.CreateMigrated(Dir);
        using var c = Open(_template);
        Run(c, $@"
        INSERT INTO Users(Id,Email,DisplayName,Role) VALUES
          ('rte','rte@x.com','Rae T.','RTE'),
          ('rm','rm@x.com','Rel Mgr','ReleaseManager'),
          ('gov1','g1@x.com','Gov One','GovernanceOfficer'),
          ('gov2','g2@x.com','Gov Two','GovernanceOfficer'),
          ('dev','dev@x.com','Dev','Viewer');
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt)
          VALUES('t1','R26.10','2026-10-30','High','{Now}','{Now}');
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
        INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) SELECT 'default', Id, Role, '{Now}' FROM Users;");   // the role triggers read the membership role (REOS-105)
    }

    public static DbConnection Open(string path) => TestDb.Open(path);

    public static void Run(DbConnection c, string sql, params object?[] p) => TestDb.Run(c, sql, p);

    /// <summary>Translates positional '?' into named parameters (both providers bind them by name).</summary>
    public static void Bind(DbCommand cmd, string sql, object?[] p) => TestDb.Bind(cmd, sql, p);

    public DbConnection Fresh() => Open(FreshPath());

    /// <summary>A private copy of the seeded template: a file path on SQLite, a database name on Postgres.</summary>
    public string FreshPath()
    {
        var h = TestDb.CloneTemplate(_template, Dir, $"case{Interlocked.Increment(ref _n)}.db");
        _cases.Add(h);
        return h;
    }

    public void Dispose() { TestDb.ReleaseFiles(); TestDb.DropAll(_cases); TestDb.Drop(_template); try { Directory.Delete(Dir, true); } catch (IOException) { } }
}

public class TriggerSuiteTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string Now = TriggerSuiteFixture.Now;

    // ---- helpers mirroring the oracle -------------------------------------------------------------
    private static void Check(DbConnection db, string sql, bool shouldPass, string label, object?[]? p = null, string? expect = null)
    {
        bool ok; string msg;
        try { TriggerSuiteFixture.Run(db, sql, p ?? []); ok = shouldPass; msg = "allowed"; }
        catch (DbException e) when (TestDb.IsRuleViolation(e, out var text))   // SQLite error 19 or the Postgres rule/constraint SQLSTATE (REOS-225)
        {
            ok = !shouldPass && (expect is null || text.Contains(expect)); msg = $"blocked: {e.Message}";
        }
        Assert.True(ok, $"{label} ({(shouldPass ? "expected allowed" : $"expected blocked, containing '{expect}'")}) -> {msg}");
    }

    private static void AssertTrue(bool cond, string label, string detail = "") => Assert.True(cond, $"{label} {detail}");
    private static void Exec(DbConnection db, string sql, params object?[] p) => TriggerSuiteFixture.Run(db, sql, p);

    private static List<object?[]> Rows(DbConnection db, string sql, params object?[] p)
    {
        using var cmd = db.CreateCommand();
        TriggerSuiteFixture.Bind(cmd, sql, p);
        using var r = cmd.ExecuteReader();
        var rows = new List<object?[]>();
        while (r.Read()) { var row = new object?[r.FieldCount]; r.GetValues(row!); rows.Add(row.Select(v => v is DBNull ? null : v is short or int or byte ? Convert.ToInt64(v) : v).ToArray()); }   // REOS-225: Npgsql returns int4/int2 where SQLite returns long; compare values, not widths
        return rows;
    }

    private static long Count(DbConnection db, string sql, params object?[] p) => Convert.ToInt64(Rows(db, sql, p)[0][0]);

    private static void DoneTask(DbConnection db, string tid, string who) =>
        Exec(db, "UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt=?,CompletedByUserId=?,LastChangedByUserId=? WHERE Id=?", Now, who, who, tid);

    private static void Start(DbConnection db, string gid, string who) =>
        Exec(db, "UPDATE StageGates SET Status='InProgress',LastChangedByUserId=? WHERE Id=?", who, gid);

    private static string Certify(string gid, string who, string at = Now) =>
        $"UPDATE StageGates SET Status='Certified',CertifiedByUserId='{who}',CertifiedAt='{at}',LastChangedByUserId='{who}',LastChangedAt='{at}' WHERE Id='{gid}'";

    private const string GoCond = "INSERT INTO GoNoGoConditions(Id,DecisionId,Text,OwnerUserId,ExpiresAt) VALUES(?,?,?,?,?)";
    private const string Freeze = "INSERT INTO FreezeWindows(Id,Name,Kind,StartsAt,EndsAt,ProductPattern,CreatedByUserId) VALUES(?,?,?,?,?,?,?)";
    private const string Override = "INSERT INTO FreezeOverrides(Id,FreezeWindowId,ReleaseTrainId,Reason,RequestedByUserId,ApprovedByUserId,ApprovedAt,ExpiresAt) VALUES(?,?,?,?,?,?,?,?)";
    private const string Decision = "INSERT INTO GoNoGoDecisions(Id,ReleaseTrainId,Decision,DecidedByUserId,DecidedAt,GateSnapshotJson,NewTargetReleaseDate) VALUES(?,?,?,?,?,'{}',?)";
    private const string Run = "INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES(?,?,?,?,?)";
    private const string ToExecuting = "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'";

    // ---- scenarios ----------------------------------------------------------------------------------
    /// <summary>Oracle sections 1-3 and 5-6 share one database, so they run in order in one scenario.</summary>
    [Fact]
    public void Lifecycle_compliance_executing_runbook_and_completion()
    {
        using var db = fx.Fresh();

        // Train lifecycle and gate lockout
        Check(db, "UPDATE ReleaseTrains SET CurrentStatus='Executing' WHERE Id='t1'", false, "skip Planning -> Executing", expect: "Illegal train status transition");
        Check(db, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'", false, "Gated while Code Freeze uncertified", expect: "Gate lockout");
        Check(db, Certify("g1", "rte"), false, "certify gate with an open task", expect: "open checklist tasks");
        Check(db, Certify("g2", "gov2"), false, "certify gate 2 before gate 1", expect: "earlier gate");
        DoneTask(db, "k1", "rte");
        Check(db, Certify("g1", "rte"), false, "Pending -> Certified skips In progress", expect: "Illegal gate status transition");
        Check(db, "UPDATE StageGates SET Status='InProgress' WHERE Id='g1'", true, "Pending -> In progress");
        Check(db, Certify("g1", "rte", "2026-10-22T17:05:00Z"), true, "certify Code Freeze");
        var b = Rows(db, "SELECT PlannedReleaseDate, SnapshotJson FROM Baselines WHERE ReleaseTrainId='t1'").SingleOrDefault();
        JsonElement? snap = b is null ? null : JsonDocument.Parse((string)b[1]!).RootElement;
        AssertTrue(b is not null && snap!.Value.GetProperty("products").GetArrayLength() == 2 && snap.Value.GetProperty("steps").GetArrayLength() == 2,
            "baseline auto-captured at Code Freeze", b?[0]?.ToString() ?? "");
        AssertTrue(Count(db, "SELECT count(*) FROM AuditEvents WHERE Action IN ('AutoCaptured','EvidenceLocked')") == 2, "cascaded effects are audited (baseline, evidence lock)");
        Check(db, "INSERT INTO Baselines(Id,ReleaseTrainId,CapturedAt,PlannedReleaseDate,SnapshotJson) VALUES('b2','t1',?,'2026-10-30','{}')", false, "second baseline for a train", [Now], "UNIQUE");
        Check(db, "UPDATE Baselines SET PlannedReleaseDate='2026-11-30'", false, "edit baseline", expect: "immutable");
        Check(db, "DELETE FROM Baselines", false, "delete baseline", expect: "immutable");
        Check(db, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'", true, "Planning -> Gated");
        var rows = Rows(db, "SELECT FromStatus,ToStatus,OccurredAt FROM GateTransitions WHERE StageGateId='g1' ORDER BY Id");
        AssertTrue(rows.Count == 2 && (string)rows[1][2]! == "2026-10-22T17:05:00Z", "transition log uses the service clock (LastChangedAt)", string.Join(";", rows.Select(r => string.Join(",", r))));
        Check(db, "DELETE FROM GateTransitions", false, "delete gate transition log", expect: "append-only");
        Check(db, "UPDATE StageGates SET Status='Failed',CertifiedByUserId=NULL,CertifiedAt=NULL WHERE Id='g1'", false, "Certified -> Failed without reopening", expect: "Illegal gate status transition");

        // Compliance gate: role, segregation of duties, waiver
        DoneTask(db, "k2", "gov1");
        Check(db, Certify("g2", "rm"), false, "Release Manager certifies Compliance gate", expect: "Governance Officers only");
        Check(db, Certify("g2", "gov1"), false, "certifier also completed a task in the gate (SoD)", expect: "Segregation of duties");
        Check(db, "UPDATE StageGates SET Status='Waived',CertifiedByUserId='gov1',CertifiedAt=?,LastChangedByUserId='gov1' WHERE Id='g2'", false, "waive without approved waiver", [Now], "second approver");
        Exec(db, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('w1','g2','Pen-test vendor slipped; CISO accepted risk','gov1',?)", Now);
        Check(db, "UPDATE GateWaivers SET ApprovedByUserId='gov1',ApprovedAt=? WHERE Id='w1'", false, "waiver self-approval", [Now], "CHECK");
        Check(db, "UPDATE GateWaivers SET ApprovedByUserId='rm',ApprovedAt=? WHERE Id='w1'", false, "waiver approved by a Release Manager", [Now], "approved by a Governance Officer");
        Check(db, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('w2','g2','too short','gov1',?)", false, "waiver reason under 20 chars", [Now], "CHECK");
        Check(db, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,ApprovedByUserId,RequestedAt,ApprovedAt) VALUES('w3','g2','Inserted already approved by a viewer','gov1','dev',?,?)", false, "waiver inserted pre-approved by a Viewer", [Now, Now], "approved by a Governance Officer");
        Check(db, Certify("g2", "gov2"), true, "independent Governance Officer certifies");

        // Executing preconditions
        Exec(db, "UPDATE ReleaseTrains SET RiskTier='Moderate' WHERE Id='t1'");
        Check(db, ToExecuting, false, "Executing with no Go decision", expect: "recorded Go decision");
        Exec(db, Decision, "d1", "t1", "NoGo", "rm", "2026-10-29T15:00:00Z", "2026-11-06");
        Check(db, ToExecuting, false, "Executing when latest decision is NoGo", expect: "recorded Go decision");
        Check(db, GoCond, false, "condition on a NoGo decision", ["c0", "d1", "x", "rm", "2099-01-01T00:00:00Z"], "GoWithConditions");
        Exec(db, Decision, "d2", "t1", "GoWithConditions", "rm", "2026-10-29T16:00:00Z", null);
        Check(db, GoCond, true, "expiring condition on a conditional Go", ["c1", "d2", "Load test by 22:00", "rte", "2000-01-01T00:00:00Z"]);
        Check(db, "UPDATE GoNoGoDecisions SET Decision='Go'", false, "edit a recorded decision", expect: "immutable");
        Check(db, ToExecuting, false, "Executing with an expired, unclosed condition", expect: "condition expired");
        Exec(db, "UPDATE GoNoGoConditions SET ClosedAt=?, ClosedByUserId='rte' WHERE Id='c1'", Now);
        Exec(db, "UPDATE ReleaseTrains SET RiskTier='High' WHERE Id='t1'");
        Check(db, ToExecuting, false, "High risk with no rehearsed rollback", expect: "rehearsed rollback");
        Check(db, "UPDATE ReleaseTrains SET RollbackRehearsedAt=?, RollbackRehearsedByUserId='rte' WHERE Id='t1'", true, "record rollback rehearsal", [Now]);
        Check(db, Run, false, "Live run before Executing", ["r1", "t1", "Live", Now, "rte"], "requires the train to be Executing");
        Check(db, Run, true, "Rehearsal run any time", ["r0", "t1", "Rehearsal", Now, "rte"]);
        Check(db, ToExecuting, true, "Gated -> Executing");

        // Runbook execution
        Check(db, Run, true, "start Live run", ["r1", "t1", "Live", Now, "rte"]);
        Check(db, Run, false, "second concurrent Live run", ["r2", "t1", "Live", Now, "rte"], "UNIQUE");
        Exec(db, "INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e1','r1','s1'),('e2','r1','s2')");
        Check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:12:00Z' WHERE Id='e2'", false, "start step before its dependency is done", expect: "Dependency not complete");
        Check(db, "UPDATE StepExecutions SET Status='Skipped' WHERE Id='e1'", false, "skip without a comment", expect: "CHECK");
        Check(db, "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:01:00Z' WHERE Id='e1'", true, "start step 1");
        Check(db, "UPDATE StepExecutions SET Status='Done',ActualEndAt='2026-10-30T02:14:00Z' WHERE Id='e1'", true, "finish step 1");
        Exec(db, Freeze, "f1", "Q4 close freeze", "Freeze", "2026-10-30T00:00:00Z", "2026-10-31T00:00:00Z", "Payments*", "gov1");
        const string StartDeploy = "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:15:00Z' WHERE Id='e2'";
        Check(db, StartDeploy, false, "Deploy step inside matching freeze, no override", expect: "Freeze window");
        const string R = "Regulatory fix must ship before month-end close";
        Check(db, Override, false, "freeze override self-approved", ["o0", "f1", "t1", R, "rm", "rm", Now, "2026-10-30T06:00:00Z"], "CHECK");
        Check(db, Override, false, "freeze override approved by an RTE", ["o0", "f1", "t1", R, "rm", "rte", Now, "2026-10-30T06:00:00Z"], "Release Manager or Governance Officer");
        Exec(db, Override, "o1", "f1", "t1", R, "rm", "gov1", Now, "2026-10-30T02:10:00Z");
        Check(db, StartDeploy, false, "override expired before step start", expect: "Freeze window");
        Check(db, "UPDATE FreezeOverrides SET ExpiresAt='2099-01-01T00:00:00Z' WHERE Id='o1'", false, "extend an override in place", expect: "immutable");
        Check(db, "DELETE FROM FreezeOverrides WHERE Id='o1'", false, "delete an override", expect: "immutable");
        Check(db, Override, true, "renew override with a new row", ["o2", "f1", "t1", R, "rm", "gov1", Now, "2026-10-30T06:00:00Z"]);
        Check(db, StartDeploy, true, "Deploy step with valid override");

        // Completion and PIR
        Check(db, "UPDATE ReleaseTrains SET CurrentStatus='Complete' WHERE Id='t1'", false, "Complete without close code", expect: "CHECK");
        Check(db, "UPDATE ReleaseTrains SET CurrentStatus='Complete', CloseCode='SuccessfulWithIssues', LastChangedByUserId='rte', LastChangedAt='2026-10-30T09:30:00Z' WHERE Id='t1'", true, "Complete, successful with issues");
        var pir = Rows(db, "SELECT RequiredReason, Status FROM PostImplementationReviews WHERE ReleaseTrainId='t1'").SingleOrDefault();
        AssertTrue(pir is not null && (string)pir[0]! == "CloseCode=SuccessfulWithIssues" && (string)pir[1]! == "Required", "PIR auto-required", pir is null ? "none" : string.Join(",", pir));
        var a = Rows(db, "SELECT a.ActorUserId, a.OccurredAt, a.EntityId = p.Id FROM AuditEvents a JOIN PostImplementationReviews p ON p.ReleaseTrainId='t1' WHERE a.Action='AutoRequired'").SingleOrDefault();
        AssertTrue(a is not null && (string)a[0]! == "rte" && (string)a[1]! == "2026-10-30T09:30:00Z" && Convert.ToInt64(a[2]) == 1, "PIR creation audited: actor, service time, PIR id", a is null ? "none" : string.Join(",", a));
        AssertTrue(Count(db, "SELECT count(*) FROM AuditEvents WHERE WorkspaceId IS NOT 'default'") == 0, "every audit row of the default workspace's release (service and trigger rows) is filed under it");
    }

    [Fact]
    public void Executing_needs_a_baseline_and_gate_reopen_needs_an_actor()
    {
        using var db2 = fx.Fresh();
        Exec(db2, "UPDATE ReleaseTrains SET RiskTier='Low' WHERE Id='t1'");
        Exec(db2, "UPDATE StageGates SET GateName='Build Verify' WHERE Id='g1'"); // not a freeze gate: no auto baseline
        DoneTask(db2, "k1", "rte"); Start(db2, "g1", "rte"); Exec(db2, Certify("g1", "rte"));
        Exec(db2, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'");
        DoneTask(db2, "k2", "gov1"); Exec(db2, Certify("g2", "gov2"));
        Exec(db2, Decision, "d1", "t1", "Go", "rm", Now, null);
        Check(db2, ToExecuting, false, "Executing with no baseline captured", expect: "baseline");
        Check(db2, "UPDATE StageGates SET Status='InProgress',CertifiedByUserId=NULL,CertifiedAt=NULL WHERE Id='g2'", true, "reopen a certified gate (Certified -> In progress)");
        Check(db2, "UPDATE StageGates SET Status='Failed' WHERE Id='g2'", true, "In progress -> Failed");
        Check(db2, "UPDATE StageGates SET Status='InProgress', LastChangedByUserId=NULL WHERE Id='g2'", false, "gate status change with no actor", expect: "LastChangedByUserId");
    }

    [Fact]
    public void Condition_expiry_follows_the_service_clock()
    {
        using var db4 = fx.Fresh();
        Exec(db4, "UPDATE ReleaseTrains SET RiskTier='Low' WHERE Id='t1'");
        DoneTask(db4, "k1", "rte"); Start(db4, "g1", "rte"); Exec(db4, Certify("g1", "rte"));
        Exec(db4, "UPDATE ReleaseTrains SET CurrentStatus='Gated' WHERE Id='t1'");
        DoneTask(db4, "k2", "gov1"); Exec(db4, Certify("g2", "gov2"));
        Exec(db4, Decision, "d9", "t1", "GoWithConditions", "rm", "2026-10-29T15:00:00Z", null);
        Exec(db4, GoCond, "c9", "d9", "CISO sign-off", "gov1", "2026-10-30T05:30:00Z");
        Check(db4, "UPDATE ReleaseTrains SET CurrentStatus='Executing', LastChangedAt='2026-10-30T06:00:00Z' WHERE Id='t1'", false, "service clock past condition expiry", expect: "condition expired");
        Check(db4, "UPDATE ReleaseTrains SET CurrentStatus='Executing', LastChangedAt='2026-10-30T05:00:00Z' WHERE Id='t1'", true, "service clock before condition expiry");
    }

    /// <summary>Also the state the audit/dispatch/import section of the oracle continues from.</summary>
    [Fact]
    public void Decertify_on_change_evidence_locking_and_supporting_tables()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Attachments(Id,ReleaseTrainId,EntityType,EntityId,FileName,ContentType,SizeBytes,Sha256,StoragePath,UploadedByUserId,UploadedAt) VALUES('a1','t1','Task','k1','tags.txt','text/plain',120,?,'/ev/a1','rte',?)", new string('a', 64), Now);
        DoneTask(db, "k1", "rte"); Start(db, "g1", "rte"); Exec(db, Certify("g1", "rte"));
        AssertTrue(Count(db, "SELECT IsLocked FROM Attachments WHERE Id='a1'") == 1, "evidence locked when gate certifies");
        Check(db, "UPDATE Attachments SET IsLocked=0 WHERE Id='a1'", false, "unlock locked evidence", expect: "locked evidence");
        Check(db, "DELETE FROM Attachments WHERE Id='a1'", false, "delete locked evidence", expect: "locked evidence");
        Check(db, "UPDATE Attachments SET FileName='x' WHERE Id='a1'", false, "rename locked evidence", expect: "locked evidence");
        Exec(db, "UPDATE ChecklistTasks SET IsCompleted=0,CompletedAt=NULL,CompletedByUserId=NULL,LastChangedByUserId='dev',LastChangedAt='2026-10-21T09:00:00Z' WHERE Id='k1'");
        var g = Rows(db, "SELECT Status, LastChangedByUserId FROM StageGates WHERE Id='g1'").Single();
        AssertTrue((string)g[0]! == "InProgress" && (string)g[1]! == "dev", "reopening a task decertifies its gate, actor = reopener", string.Join(",", g));
        AssertTrue(Count(db, "SELECT count(*) FROM AuditEvents WHERE Action='Decertified' AND ActorUserId='dev'") == 1, "decertify is audited with the reopener");
        DoneTask(db, "k1", "rte"); Exec(db, Certify("g1", "rte"));
        Exec(db, "INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder,LastChangedByUserId) VALUES('k9','g1','Late add','rte',2,'rm')");
        g = Rows(db, "SELECT Status, LastChangedByUserId FROM StageGates WHERE Id='g1'").Single();
        AssertTrue((string)g[0]! == "InProgress" && (string)g[1]! == "rm", "adding a task to a certified gate decertifies it, actor = adder", string.Join(",", g));

        // Audit, dispatches, imports, integrations, session (same database, as in the oracle)
        Exec(db, "INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action) VALUES(?,'Train','t1','Create')", Now);
        Check(db, "UPDATE AuditEvents SET Action='x'", false, "edit audit row", expect: "append-only");
        Check(db, "DELETE FROM AuditEvents", false, "delete audit row", expect: "append-only");
        Exec(db, "INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct1','t1','T-1','All','s','b')");
        Exec(db, "INSERT INTO CommDispatches(Id,CommTemplateId,Channel,HydratedSubject,HydratedBody,DispatchedByUserId,DispatchedAt,Outcome) VALUES('cd1','ct1','Copy','s','b','rte',?,'Handed')", Now);
        Check(db, "UPDATE CommDispatches SET HydratedBody='edited'", false, "edit a sent message", expect: "immutable");
        Check(db, "DELETE FROM CommDispatches", false, "delete a sent message", expect: "immutable");
        Exec(db, "INSERT INTO ImportJobs(Id,Kind,FileName,Sha256,RowCount,ErrorCount,ErrorsJson,Status,UploadedByUserId,CreatedAt) VALUES('i1','Tasks','t.csv','x',40,2,'[{\"row\":7,\"column\":\"Owner\",\"message\":\"unknown @ops-db\"}]','Previewed','rte',?)", Now);
        Check(db, "UPDATE ImportJobs SET Status='Committed' WHERE Id='i1'", false, "commit import with row errors", expect: "row errors");
        Check(db, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h1','x','hooks.example.com','https://hooks.example.com/T/B/secret',?,'Generic')", false, "webhook URL stored in clear", [new string('a', 64)], "CHECK");
        Exec(db, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h2','x','hooks.example.com','CfDJ8AAAA',?,'Generic')", new string('b', 64));
        Check(db, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h3','y','hooks.example.com','CfDJ8BBBB',?,'Generic')", false, "same webhook address twice (keyed hash)", [new string('b', 64)], "UNIQUE");
        Check(db, "INSERT INTO UserSessionState(UserId,ClientId,SchemaVersion,UIStateJson,LastActivityAt) VALUES('rte','c1',1,'{bad',?)", false, "invalid UI state JSON", [Now], "CHECK");
        const string Alert = "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('{0}','{1}','{2}','{3}','{4}',?,?)";
        Check(db, string.Format(Alert, "x1", "Jira", "AuthFailed", "fp1", "401"), true, "open sync alert", [Now, Now]);
        Check(db, string.Format(Alert, "x2", "Jira", "AuthFailed", "fp1", "401"), false, "duplicate open alert (must increment count)", [Now, Now], "UNIQUE");
        Check(db, string.Format(Alert, "x3", "SyncEngine", "Stalled", "fp2", "no cycle in 15 min"), true, "watchdog stall is storable", [Now, Now]);
        Check(db, string.Format(Alert, "x4", "Backup", "BackupFailed", "fp3", "disk full"), true, "backup failure is storable", [Now, Now]);
        Exec(db, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('it1','rte',?,?)", new string('b', 64), Now);
        Check(db, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('it2','rte',?,?)", false, "second active ICS token for a user", [new string('c', 64), Now], "UNIQUE");
        Check(db, "INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw1','t1','2026-10-30T06:00:00Z','2026-10-30T10:00:00Z')", true, "deployment window");
        Check(db, "INSERT INTO DeploymentWindows(Id,ReleaseTrainId,StartsAt,EndsAt) VALUES('dw2','t1','2026-10-31T06:00:00Z','2026-10-31T10:00:00Z')", false, "second window for a train (one per train in v1)", expect: "UNIQUE");

        // Identity binding and sign-out (Q-SEC-B8, Q-SEC-B5)
        Check(db, "UPDATE Users SET IdpIssuer='https://idp.example/',IdpSubject='sub-rte' WHERE Id='rte'", true, "bind a user to an IdP issuer + subject");
        Check(db, "UPDATE Users SET IdpIssuer='https://idp.example/',IdpSubject='sub-rte' WHERE Id='rm'", false, "same issuer + subject bound to a second user", expect: "UNIQUE");
        Check(db, "UPDATE Users SET IdpIssuer='https://other.example/',IdpSubject='sub-rte' WHERE Id='rm'", true, "same subject at another issuer is another identity");
        Check(db, "UPDATE Users SET IdpIssuer='https://idp.example/' WHERE Id='dev'", false, "issuer without subject", expect: "CHECK");
        Check(db, "INSERT INTO SessionRevocations(SessionId,UserId,RevokedAt,ExpiresAt) VALUES('ab12','rte',?,'2026-10-21T02:00:00Z')", true, "record a signed-out session", [Now]);
        Check(db, "INSERT INTO SessionRevocations(SessionId,UserId,RevokedAt,ExpiresAt) VALUES('ab12','rte',?,'2026-10-21T02:00:00Z')", false, "same session revoked twice", [Now], "UNIQUE");
        AssertTrue(Count(db, "SELECT count(*) FROM AuditEvents WHERE WorkspaceId IS NOT 'default'") == 0, "every audit row of the default workspace's release (service and trigger rows) is filed under it");
    }

    [Fact]
    public void Open_item_14_empty_Compliance_gate()
    {
        using var db3 = fx.Fresh();
        DoneTask(db3, "k1", "rte"); Start(db3, "g1", "rte"); Exec(db3, Certify("g1", "rte"));
        Exec(db3, "DELETE FROM ChecklistTasks WHERE Id='k2'");
        Check(db3, Certify("g2", "gov2"), false, "certify Compliance gate with zero tasks", expect: "at least one task");
        Exec(db3, "UPDATE StageGates SET GateClass='Standard' WHERE Id='g2'");
        Check(db3, Certify("g2", "gov2"), true, "Standard gate with zero tasks may certify");
    }

    [Fact]
    public void Train_milestones_informational_key_dates()
    {
        using var db5 = fx.Fresh();
        Exec(db5, "INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops')");
        const string M = "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerUserId,OwnerTeamId,IsDone,DoneAt,DoneByUserId) VALUES(?,'t1',?,?,?,?,?,?,?)";
        Check(db5, M, true, "milestone with no owner", ["m1", "Code complete", "2026-10-16", null, null, 0, null, null]);
        Check(db5, M, false, "milestone owned by a user and a team", ["m2", "UAT sign-off", "2026-10-21", "rte", "tm1", 0, null, null], "CHECK");
        Check(db5, M, false, "milestone name over 200 characters", ["m3", new string('x', 201), "2026-10-21", null, null, 0, null, null], "CHECK");
        Check(db5, M, false, "milestone due date that is not a date", ["m4", "UAT sign-off", "2026-10-32", null, null, 0, null, null], "CHECK");
        Check(db5, M, false, "done milestone without who and when", ["m5", "UAT sign-off", "2026-10-21", null, "tm1", 1, null, null], "CHECK");
    }

    [Fact]
    public void Workspaces_membership_uniqueness_and_boundary()
    {
        using var db6 = fx.Fresh();
        static string H(char c) => new(c, 64);
        Exec(db6, $@"
        INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu','{Now}');
        INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
        INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','ops','Ops EU','w2');
        INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind,WorkspaceId) VALUES('h2','EU','hooks.example.com','CfDJ8EU','{H('e')}','Generic','w2');
        INSERT INTO TrainTemplates(Id,Name) VALUES('tp1','Monthly');
        INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('tp2','Monthly','w2');
        INSERT INTO CommTemplateLibrary(Id,TemplateType,Name,Audience,SubjectLine,MarkdownBody,WorkspaceId) VALUES('lib2','Tminus28','T-28','All','s','b','w2');
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{Now}','{Now}','w2');
        INSERT INTO BundledProducts(Id,ReleaseTrainId,ProductName,VersionTag,ProjectCode) VALUES('p9','t2','EU API','1.0.0','EU');
        INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,LastChangedByUserId) VALUES('gw','t2','Readiness',1,3,'2026-11-25','rte','rte');
        INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s9','t2','R-001','EU deploy','rte','2026-11-30T02:00:00Z',10);
        INSERT INTO FreezeWindows(Id,Name,StartsAt,EndsAt,CreatedByUserId,WorkspaceId) VALUES('f2','EU freeze','2026-10-01T00:00:00Z','2026-12-31T00:00:00Z','rm','w2');");
        var dw = Rows(db6, "SELECT Name, Slug FROM Workspaces WHERE Id='default'").Single();
        AssertTrue((string)dw[0]! == "Default" && (string)dw[1]! == "default", "the default workspace exists in a new database");
        AssertTrue((string)Rows(db6, "SELECT WorkspaceId FROM ReleaseTrains WHERE Id='t1'").Single()[0]! == "default", "a root row written without a workspace lands in the default one");
        var roots = Rows(db6, "SELECT m.name FROM sqlite_master m WHERE m.type='table' AND m.name NOT IN ('Workspaces','WorkspaceMembers','WorkspaceModules','AiWorkspaceSettings') AND m.name NOT LIKE '__EF%' AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name='WorkspaceId')")
            .Select(r => (string)r[0]!).Order().ToList();
        string[] expectedRoots = ["Teams", "Holidays", "TrainTemplates", "CommTemplateLibrary", "ReleaseTrains", "FreezeWindows", "SyncAlerts", "WebhookDestinations",
            "Notifications", "ImportJobs", "ExportJobs", "IcsTokens", "ConnectorState", "AuditEvents",
            "ReleaseTypes", "ReleaseVersions", "Environments", "Clients", "ReleaseClientDates", "CatalogServices", "IngestKeys", "Deployments", "MetricSamples", "MetricRollups", "ThresholdBreaches", "DeploymentControlActions",
            "ApprovalPolicies", "Approvals", "ApiTokens", "IdempotencyKeys", "WebhookSubscriptions", "WebhookDeliveries", "WebhookDeliveryAttempts", "ChangeRequests", "CabMeetings", "CabMeetingSeries", "AiActions", "EmailOutbox", "EmailSuppressions", "NotificationPreferences", "AiAllowancePeriods", "AiUsageLedger", "AiCreditPacks", "InboundWebhookEndpoints", "InboundWebhookDeliveries", "JiraWritebackSettings", "JiraWritebacks", "ExecDigestSettings", "ExecDigestRecipients", "ExecDigestSends", "ScheduledReports", "ScheduledReportRecipients", "ScheduledReportSends", "ServiceNowWritebackSettings", "ServiceNowChanges", "ServiceNowCabObservations",
            "GitHubInstallations", "GitHubRepositories", "GitHubPullRequests", "GitHubTags", "GitHubManifests", "GitHubManifestItems", "Microsoft365Settings", "Microsoft365Items", "SecretAccessLog", "SlackConnections", "SlackUserLinks", "SlackMessages", "SlackEvents", "GitHubProtectionApps", "GitHubProtectionRules", "GitHubProtectionDecisions"];
        AssertTrue(roots.SequenceEqual(expectedRoots.Order()), "WorkspaceId on every root table, and only there", string.Join(",", roots));
        // UPGRADE 038 (REOS-198): four tables are covered by a BEFORE UPDATE rule with no column list (nothing in them ever changes) that fires first, so they carry no separate move rule
        var ImmutableCover = new Dictionary<string, string> { ["AiCreditPacks"] = "trg_AiPack_Immutable", ["GitHubManifests"] = "trg_GitHub_ManifestIsSnapshot", ["GitHubManifestItems"] = "trg_GitHub_ManifestItemIsSnapshot", ["ServiceNowCabObservations"] = "trg_SN_CabObservationIsEvidence" };
        var moving = roots.Where(t => t is not ("AuditEvents" or "SecretAccessLog") && Count(db6, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name=?", ImmutableCover.GetValueOrDefault(t, $"trg_Ws_{t}_Update")) == 0).ToList();
        AssertTrue(moving.Count == 0, "every root table but the append-only audit log and secret access log refuses a change of workspace", string.Join(",", moving));
        Check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','X','Payments-EU',?)", false, "workspace slug with capitals", [Now], "CHECK");
        Check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','X','payments eu',?)", false, "workspace slug with a space", [Now], "CHECK");
        Check(db6, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w3','  ','w3',?)", false, "blank workspace name", [Now], "CHECK");
        Check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE',?)", true, "a person is a member of a second workspace", [Now]);
        Check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','Viewer',?)", false, "the same person twice in one workspace", [Now], "UNIQUE");
        Check(db6, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rm','Admin',?)", false, "a role outside the four", [Now], "CHECK");
        Check(db6, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm3','OPS','Ops again','w2')", false, "team handle twice in one workspace (any case)", expect: "UNIQUE");
        Check(db6, "INSERT INTO Holidays(Day,Name) VALUES('2026-12-25','Christmas')", true, "a holiday in the default workspace");
        Check(db6, "INSERT INTO Holidays(Day,Name,WorkspaceId) VALUES('2026-12-25','Christmas','w2')", true, "the same holiday in another workspace");
        Check(db6, "INSERT INTO Holidays(Day,Name) VALUES('2026-12-25','Xmas')", false, "the same day twice in one workspace", expect: "UNIQUE");
        Check(db6, "INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('tp3','Monthly','w2')", false, "template name twice in one workspace", expect: "UNIQUE");
        Check(db6, "INSERT INTO ConnectorState(SourceSystem,BaseUrl) VALUES('Jira','https://a.example')", true, "Jira connector in the default workspace");
        Check(db6, "INSERT INTO ConnectorState(SourceSystem,BaseUrl,WorkspaceId) VALUES('Jira','https://b.example','w2')", true, "a second Jira connector in another workspace");
        Exec(db6, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt) VALUES('ic1','rte',?,?)", H('1'), Now);
        Check(db6, "INSERT INTO IcsTokens(Id,UserId,TokenSha256,CreatedAt,WorkspaceId) VALUES('ic2','rte',?,?,'w2')", true, "a calendar feed per workspace for the same person", [H('2'), Now]);
        Check(db6, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind) VALUES('h3','Same','hooks.example.com','CfDJ8X',?,'Generic')", false, "one address is one destination on the host", [H('e')], "UNIQUE");
        Check(db6, "UPDATE ReleaseTrains SET WorkspaceId='w2' WHERE Id='t1'", false, "move a train to another workspace", expect: "cannot move to another workspace");
        Check(db6, "UPDATE Holidays SET WorkspaceId='w2' WHERE WorkspaceId='default'", false, "move a holiday to another workspace", expect: "cannot move to another workspace");
        Check(db6, "UPDATE SyncAlerts SET WorkspaceId=NULL", true, "no alert rows: nothing to move");
        Check(db6, "UPDATE Teams SET Name='Operations' WHERE Id='tm1'", true, "edit a root row in place");
        const string Tr = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,TemplateId,ClonedFromTrainId) VALUES(?,'x','2026-12-01',?,?,?,?)";
        Check(db6, Tr, false, "train from another workspace's template", ["t5", Now, Now, "tp2", null], "template belongs to another workspace");
        Check(db6, Tr, false, "train cloned from another workspace's train", ["t5", Now, Now, null, "t2"], "cloned-from train belongs to another workspace");
        Check(db6, Tr, true, "train from its own workspace's template, cloned from its own train", ["t5", Now, Now, "tp1", "t1"]);
        Check(db6, "UPDATE ReleaseTrains SET TemplateId='tp2' WHERE Id='t5'", false, "point a train at another workspace's template", expect: "template belongs to another workspace");
        Check(db6, Tr, false, "a missing template is still a foreign-key error", ["t6", Now, Now, "nope", null], "FOREIGN KEY");
        Check(db6, "UPDATE Teams SET WebhookDestinationId='h2' WHERE Id='tm1'", false, "team channel from another workspace", expect: "webhook destination belongs to another workspace");
        Check(db6, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerTeamId) VALUES('g9','t1','CAB',9,1,'2026-10-29','tm2')", false, "gate owned by another workspace's team", expect: "team belongs to another workspace");
        Check(db6, "UPDATE StageGates SET OwnerUserId=NULL, OwnerTeamId='tm2' WHERE Id='g1'", false, "gate handed to another workspace's team", expect: "team belongs to another workspace");
        Check(db6, "UPDATE StageGates SET OwnerUserId=NULL, OwnerTeamId='tm1' WHERE Id='g1'", true, "gate handed to its own workspace's team");
        Check(db6, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerTeamId) VALUES('g9','t1','CAB',9,1,'2026-10-29','nope')", false, "a missing team is still a foreign-key error", expect: "FOREIGN KEY");
        Check(db6, "INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerTeamId,SequenceOrder) VALUES('k9','g1','x','tm2',9)", false, "task owned by another workspace's team", expect: "team belongs to another workspace");
        Check(db6, "INSERT INTO ChecklistTasks(Id,StageGateId,BundledProductId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('k9','g1','p9','x','rte',9)", false, "task for another train's product", expect: "product belongs to another train");
        Check(db6, "UPDATE ChecklistTasks SET StageGateId='gw' WHERE Id='k1'", false, "task moved to another train's gate", expect: "cannot move to another train");
        Check(db6, "UPDATE ChecklistTasks SET StageGateId='g2' WHERE Id='k1'", true, "task moved to another gate of its train");
        Check(db6, "UPDATE StageGates SET ReleaseTrainId='t2' WHERE Id='g2'", false, "gate moved to another train", expect: "cannot move to another train");
        Check(db6, "UPDATE BundledProducts SET ReleaseTrainId='t2' WHERE Id='p2'", false, "product moved to another train", expect: "cannot move to another train");
        Check(db6, "INSERT INTO RunbookSteps(Id,ReleaseTrainId,BundledProductId,StepCode,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s8','t1','p9','R-009','x','rte',?,5)", false, "runbook step for another train's product", [Now], "product belongs to another train");
        Check(db6, "INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Title,OwnerTeamId,PlannedStartAt,PlannedDurationMin) VALUES('s8','t1','R-009','x','tm2',?,5)", false, "runbook step owned by another workspace's team", [Now], "team belongs to another workspace");
        Check(db6, "INSERT INTO StepDependencies(StepId,DependsOnStepId) VALUES('s1','s9')", false, "step depends on another train's step", expect: "step belongs to another train");
        Exec(db6, "INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r9','t1','Rehearsal',?,'rte')", Now);
        Check(db6, "INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e9','r9','s9')", false, "a run executes another train's step", expect: "step belongs to another train");
        Check(db6, "INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e9','r9','s1')", true, "a run executes its own train's step");
        Check(db6, "INSERT INTO Blockers(Id,ReleaseTrainId,StageGateId,Title,Severity,RaisedAt) VALUES('b9','t1','gw','x','High',?)", false, "blocker on another train's gate", [Now], "gate belongs to another train");
        Check(db6, "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerTeamId) VALUES('m9','t1','UAT','2026-10-21','tm2')", false, "milestone owned by another workspace's team", expect: "team belongs to another workspace");
        Check(db6, "INSERT INTO TemplateGates(Id,TemplateId,GateName,SequenceOrder,OffsetDays,RequiredBeforeStatus,OwnerTeamId) VALUES('tg1','tp1','CAB',1,2,'Gated','tm2')", false, "template gate owned by another workspace's team", expect: "team belongs to another workspace");
        Check(db6, "INSERT INTO TemplateSteps(Id,TemplateId,StepCode,Section,Title,OffsetMinutes,PlannedDurationMin,OwnerTeamId) VALUES('ts1','tp2','R-1','Deploy','x',0,5,'tm2')", true, "template step owned by its own workspace's team");
        Check(db6, "INSERT INTO TemplateCommSchedule(Id,TemplateId,LibraryTemplateId,OffsetDays) VALUES('tc1','tp1','lib2',-28)", false, "template schedules another workspace's library template", expect: "library template belongs to another workspace");
        Check(db6, "INSERT INTO CommTemplates(Id,ReleaseTrainId,LibraryTemplateId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct1','t1','lib2','Tminus28','All','s','b')", false, "train copies another workspace's library template", expect: "library template belongs to another workspace");
        Exec(db6, "INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct2','t2','Tminus28','All','s','b')");
        Check(db6, "INSERT INTO CommSchedule(Id,ReleaseTrainId,CommTemplateId,DueAt) VALUES('cs1','t1','ct2',?)", false, "train schedules another train's message", [Now], "communication template belongs to another train");
        Exec(db6, "INSERT INTO CommTemplates(Id,ReleaseTrainId,TemplateType,Audience,SubjectLine,MarkdownBody) VALUES('ct3','t1','Tminus28','All','s','b')");
        Check(db6, "INSERT INTO CommDispatches(Id,CommTemplateId,Channel,WebhookDestinationId,HydratedSubject,HydratedBody,DispatchedByUserId,DispatchedAt,Outcome) VALUES('d1','ct3','Webhook','h2','s','b','rte',?,'Handed')", false, "message sent to another workspace's webhook", [Now], "webhook destination belongs to another workspace");
        Check(db6, "INSERT INTO FreezeOverrides(Id,FreezeWindowId,ReleaseTrainId,Reason,RequestedByUserId,ApprovedByUserId,ApprovedAt,ExpiresAt) VALUES('o9','f2','t1','Emergency payments fix for EU',?,?,?,?)", false, "override of another workspace's freeze", ["rm", "gov1", Now, "2026-10-30T06:00:00Z"], "freeze window belongs to another workspace");
        Check(db6, "INSERT INTO SyncAlerts(Id,ReleaseTrainId,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt,WorkspaceId) VALUES('a9','t1','Jira','NotFound','fp9','x',?,?,'w2')", false, "alert about another workspace's train", [Now, Now], "train belongs to another workspace");
        Check(db6, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt,WorkspaceId) VALUES('a9','Backup','BackupFailed','fp9','disk full',?,?,NULL)", true, "host-wide alert (no workspace)", [Now, Now]);
        Exec(db6, "INSERT INTO ExportJobs(Id,Kind,FileName,RequestedByUserId,CreatedAt,WorkspaceId) VALUES('x9','EvidencePackPdf','e.pdf','rte',?,'w2')", Now);
        Check(db6, "INSERT INTO MetricSnapshots(ExportJobId,ReleaseTrainId,MetricKey,Value,CapturedAt) VALUES('x9','t1','lead_time',1,?)", false, "evidence pack snapshots another workspace's train", [Now], "train belongs to another workspace");
        Check(db6, "INSERT INTO ImportJobs(Id,Kind,ReleaseTrainId,FileName,Sha256,RowCount,Status,UploadedByUserId,CreatedAt,WorkspaceId) VALUES('i9','Tasks','t1','f.csv','x',1,'Previewed','rte',?,'w2')", false, "import into another workspace's train", [Now], "train belongs to another workspace");
        Check(db6, "INSERT INTO AuditEvents(OccurredAt,ReleaseTrainId,EntityType,EntityId,Action,WorkspaceId) VALUES(?,'t1','Train','t1','x','w2')", false, "audit row filed under another workspace than its train", [Now], "train belongs to another workspace");
        Check(db6, "INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action,WorkspaceId) VALUES(?,'User','rte','Created',NULL)", true, "host-wide audit row (accounts)", [Now]);
        Exec(db6, "UPDATE StageGates SET Status='InProgress', LastChangedByUserId='rte' WHERE Id='gw'");
        Exec(db6, Certify("gw", "rte"));
        var locked = Rows(db6, "SELECT WorkspaceId FROM AuditEvents WHERE EntityId='gw' AND Action='EvidenceLocked'");
        AssertTrue(locked.Count == 1 && (string)locked[0][0]! == "w2", "an audit row written by a trigger carries the train's workspace");
        // Freeze lockout reads the train's own workspace: an Executing train inserted directly, a Live run, a Deploy step
        Exec(db6, $@"
        INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CurrentStatus,CreatedAt,UpdatedAt) VALUES('t7','Hotfix','2026-10-30','Executing','{Now}','{Now}');
        INSERT INTO RunbookSteps(Id,ReleaseTrainId,StepCode,Section,Title,OwnerUserId,PlannedStartAt,PlannedDurationMin) VALUES('s7','t7','R-001','Deploy','Deploy','rte','2026-10-30T02:00:00Z',10);
        INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r7','t7','Live','{Now}','rte');
        INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('e7','r7','s7');");
        const string StartE7 = "UPDATE StepExecutions SET Status='Running',ActualStartAt='2026-10-30T02:00:00Z' WHERE Id='e7'";
        Check(db6, StartE7, true, "another workspace's freeze does not lock this train out");
        Exec(db6, "UPDATE StepExecutions SET Status='Scheduled',ActualStartAt=NULL WHERE Id='e7'");
        Exec(db6, "INSERT INTO FreezeWindows(Id,Name,StartsAt,EndsAt,CreatedByUserId) VALUES('f7','Year end','2026-10-01T00:00:00Z','2026-12-31T00:00:00Z','rm')");
        Check(db6, StartE7, false, "its own workspace's freeze does", expect: "Freeze window");
        // Role triggers read the role held in the train's workspace (REOS-105), never Users.Role
        Exec(db6, $@"
        INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','gov1','Viewer','{Now}'),('w2','dev','GovernanceOfficer','{Now}'),('w2','gov2','RTE','{Now}');
        INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,OwnerUserId,Status,LastChangedByUserId) VALUES('gc','t2','EU Compliance','Compliance',2,2,'2026-11-28','dev','InProgress','dev');
        INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder,IsCompleted,CompletedAt,CompletedByUserId) VALUES('kc','gc','EU evidence','rte',1,1,'{Now}','rte');
        INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES('wv9','gc','EU regulator extension granted in writing','rte','{Now}');");
        Check(db6, Certify("gc", "gov1"), false, "Compliance certifier who is only a Viewer in the train's workspace", expect: "Governance Officers only");
        Check(db6, Certify("gc", "rm"), false, "Compliance certifier who is not a member of the train's workspace", expect: "Governance Officers only");
        Check(db6, "UPDATE GateWaivers SET ApprovedByUserId='gov1',ApprovedAt=? WHERE Id='wv9'", false, "waiver approver who is a Governance Officer elsewhere only", [Now], "approved by a Governance Officer");
        Check(db6, "INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,ApprovedByUserId,RequestedAt,ApprovedAt) VALUES('wv8','gc','Inserted approved by an outsider','rte','gov2',?,?)", false, "waiver inserted pre-approved by an RTE of the workspace", [Now, Now], "approved by a Governance Officer");
        Check(db6, "UPDATE GateWaivers SET ApprovedByUserId='dev',ApprovedAt=? WHERE Id='wv9'", true, "waiver approved by the workspace's Governance Officer (a Viewer by Users.Role)", [Now]);
        Check(db6, Certify("gc", "dev"), true, "Compliance gate certified by the workspace's Governance Officer");
        Check(db6, Override, false, "freeze override approved by someone who is not a member of the train's workspace", ["o8", "f2", "t2", "Emergency payments fix for EU", "gov2", "rm", Now, "2026-10-30T06:00:00Z"], "approved by a Release Manager or Governance Officer");
        Check(db6, Override, false, "freeze override approved by a Viewer of the train's workspace", ["o8", "f2", "t2", "Emergency payments fix for EU", "gov2", "gov1", Now, "2026-10-30T06:00:00Z"], "approved by a Release Manager or Governance Officer");
        Check(db6, Override, true, "freeze override approved by the workspace's Governance Officer", ["o8", "f2", "t2", "Emergency payments fix for EU", "gov2", "dev", Now, "2026-10-30T06:00:00Z"]);
        Exec(db6, "UPDATE WorkspaceMembers SET Role='Viewer' WHERE WorkspaceId='default' AND UserId='gov2'");
        Exec(db6, "UPDATE ChecklistTasks SET IsCompleted=1,CompletedAt=?,CompletedByUserId='gov1',LastChangedByUserId='gov1' WHERE Id='k2'", Now);
        Check(db6, Certify("g2", "gov2"), false, "a Governance Officer by Users.Role whose membership is now Viewer", expect: "Governance Officers only");
    }

    [Fact]
    public void Release_model_environments_catalog_and_deployments()
    {
        using var db7 = fx.Fresh();
        Exec(db7, $@"
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,KeyPrefix) VALUES('w2','EU','eu','{Now}','EU');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tm2','euops','EU Ops','w2');
INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rm','ReleaseManager','{Now}');
INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t2','EU R1','2026-11-30','{Now}','{Now}','w2');
INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e1','Staging','Staging','{Now}'),('e2','Prod EU','Production','{Now}');
INSERT INTO Environments(Id,Name,Kind,CreatedAt,WorkspaceId) VALUES('e9','Prod','Production','{Now}','w2');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv1','payments-api','Payments API','{Now}');
INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,WorkspaceId) VALUES('sv9','payments-api','Payments API EU','{Now}','w2');
INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik1','CI','rk_ab12',printf('%064d',1),'{Now}');");
        AssertTrue((string)Rows(db7, "SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t1'").Single()[0]! == "RLS-1", "a train inserted without a key takes the workspace's next one");
        AssertTrue((string)Rows(db7, "SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t2'").Single()[0]! == "EU-1", "the key uses the train's workspace prefix and counter");
        Exec(db7, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t3','R2','2026-11-30','{Now}','{Now}')");
        var t3 = Rows(db7, "SELECT ReleaseKey, (SELECT NextKeyNumber FROM Workspaces WHERE Id='default') FROM ReleaseTrains WHERE Id='t3'").Single();
        AssertTrue((string)t3[0]! == "RLS-2" && (long)t3[1]! == 3, "keys count up");
        Exec(db7, "DELETE FROM ReleaseTrains WHERE Id='t3'");
        Exec(db7, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t4','R3','2026-11-30','{Now}','{Now}')");
        AssertTrue((string)Rows(db7, "SELECT ReleaseKey FROM ReleaseTrains WHERE Id='t4'").Single()[0]! == "RLS-3", "a deleted release's number is not reused");
        Check(db7, "UPDATE ReleaseTrains SET ReleaseKey='RLS-99' WHERE Id='t1'", false, "a release key never changes", expect: "release key never changes");
        Check(db7, "UPDATE ReleaseTrains SET ReleaseKey='RLS-1' WHERE Id='t4'", false, "a release key never changes (to another's)", expect: "release key never changes");
        Check(db7, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey) VALUES('t5','x','2026-11-30','{Now}','{Now}','RLS-1')", false, "two releases with one key in a workspace", expect: "UNIQUE");
        Check(db7, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey,WorkspaceId) VALUES('t5','x','2026-11-30','{Now}','{Now}','RLS-1','w2')", true, "the same key in another workspace");
        Check(db7, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseKey) VALUES('t6','x','2026-11-30','{Now}','{Now}','rls 7')", false, "a key with a space or lower case", expect: "CHECK");
        Check(db7, "UPDATE Workspaces SET KeyPrefix='r' WHERE Id='w2'", false, "a one-letter key prefix", expect: "CHECK");
        Check(db7, "UPDATE Workspaces SET KeyPrefix='rel' WHERE Id='w2'", false, "a lower-case key prefix", expect: "CHECK");
        Check(db7, "UPDATE Workspaces SET KeyPrefix='EU2' WHERE Id='w2'", true, "a valid key prefix");
        Check(db7, "UPDATE ReleaseTrains SET OwnerUserId='rte' WHERE Id='t1'", true, "owner who is a member of the workspace");
        Check(db7, "UPDATE ReleaseTrains SET OwnerUserId='rte' WHERE Id='t2'", false, "owner who is not a member of the train's workspace", expect: "owner is not a member of this workspace");
        Check(db7, "UPDATE ReleaseTrains SET OwnerTeamId='tm2' WHERE Id='t1'", false, "owning team of another workspace", expect: "owning team belongs to another workspace");
        Check(db7, "UPDATE ReleaseTrains SET OwnerTeamId='tm1', ReleaseBranch='release/26.10', OnCallTeamId='tm1' WHERE Id='t1'", true, "team, branch and on-call team");
        Check(db7, "UPDATE ReleaseTrains SET OnCallUserId='rm' WHERE Id='t1'", false, "on-call a person and a team", expect: "CHECK");
        Check(db7, "UPDATE ReleaseTrains SET OnCallTeamId=NULL, OnCallUserId='rm' WHERE Id='t1'", true, "on-call a person");
        Check(db7, "UPDATE ReleaseTrains SET OnCallUserId='dev' WHERE Id='t2'", false, "on-call person who is not a member of the train's workspace", expect: "on-call person is not a member of this workspace");
        Check(db7, "UPDATE ReleaseTrains SET ReleaseBranch='  ' WHERE Id='t1'", false, "a blank release branch", expect: "CHECK");
        Check(db7, "INSERT INTO ReleaseTypes(Id,Name) VALUES('ty1','CERT')", true, "a release type");
        Check(db7, "INSERT INTO ReleaseTypes(Id,Name) VALUES('ty2','cert')", false, "a release type name twice in a workspace (any case)", expect: "UNIQUE");
        Check(db7, "INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('ty3','CERT','w2')", true, "the same type name in another workspace");
        Check(db7, "UPDATE ReleaseTrains SET ReleaseTypeId='ty3' WHERE Id='t1'", false, "a release of another workspace's type", expect: "release type belongs to another workspace");
        Check(db7, "UPDATE ReleaseTrains SET ReleaseTypeId='ty1' WHERE Id='t1'", true, "a release of its workspace's type");
        Check(db7, "UPDATE ReleaseTypes SET WorkspaceId='w2' WHERE Id='ty1'", false, "a release type moved to another workspace", expect: "cannot move to another workspace");
        Check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e3','Dev','Dev',?)", false, "an environment kind outside staging and production", [Now], "CHECK");
        Check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt) VALUES('e3','staging','Staging',?)", false, "an environment name twice in a workspace (any case)", [Now], "UNIQUE");
        Check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt,ErrorRateMaxPct) VALUES('e3','UAT','Staging',?,120)", false, "an error-rate threshold over 100 %", [Now], "CHECK");
        Check(db7, "INSERT INTO Environments(Id,Name,Kind,CreatedAt,ControlWebhookDestinationId) VALUES('e3','UAT','Staging',?,'nope')", false, "a control webhook that does not exist", [Now], "FOREIGN KEY");
        Exec(db7, "INSERT INTO WebhookDestinations(Id,Name,Host,ProtectedUrl,UrlHmac,Kind,WorkspaceId) VALUES('hw2','EU hook','hooks.eu.example','CfDJ8X',printf('%064d',7),'Generic','w2')");
        Check(db7, "UPDATE Environments SET ControlWebhookDestinationId='hw2' WHERE Id='e1'", false, "environment control webhook of another workspace", expect: "webhook destination belongs to another workspace");
        Check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e1')", true, "a release targets an environment");
        Check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e9')", false, "a release targets another workspace's environment", expect: "environment belongs to another workspace");
        Check(db7, "INSERT INTO TrainEnvironments(ReleaseTrainId,EnvironmentId) VALUES('t1','e1')", false, "the same environment twice on a release", expect: "UNIQUE");
        Check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv2','PAYMENTS-API','x',?)", false, "a service key twice in a workspace (any case)", [Now], "UNIQUE");
        Check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt) VALUES('sv2','pay ments','x',?)", false, "a service key with a space", [Now], "CHECK");
        Check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,OwnerTeamId) VALUES('sv2','card-portal','Card Portal',?,'tm2')", false, "a service owned by another workspace's team", [Now], "team belongs to another workspace");
        Check(db7, "INSERT INTO CatalogServices(Id,ServiceKey,Name,CreatedAt,OwnerTeamId) VALUES('sv2','card-portal','Card Portal',?,'tm1')", true, "a service owned by its workspace's team", [Now]);
        Check(db7, "UPDATE BundledProducts SET CatalogServiceId='sv1' WHERE Id='p1'", true, "a product linked to a service of its workspace");
        Check(db7, "UPDATE BundledProducts SET CatalogServiceId='sv9' WHERE Id='p2'", false, "a product linked to another workspace's service", expect: "catalog service belongs to another workspace");
        Check(db7, "INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik2','x','rk_zz99',printf('%064d',1),?)", false, "one key hash twice", [Now], "UNIQUE");
        Check(db7, "INSERT INTO IngestKeys(Id,Name,KeyPrefix,KeySha256,CreatedAt) VALUES('ik2','x','rk_zz99','NOTHEX',?)", false, "a key hash that is not 64 hex characters", [Now], "CHECK");
        Check(db7, "UPDATE IngestKeys SET RevokedAt=? WHERE Id='ik1'", false, "revoked without saying by whom", [Now], "CHECK");
        Check(db7, "UPDATE IngestKeys SET RevokedAt=?, RevokedByUserId='rte' WHERE Id='ik1'", true, "a key revoked by a person", [Now]);
        Check(db7, "UPDATE IngestKeys SET WorkspaceId='w2' WHERE Id='ik1'", false, "a key moved to another workspace", expect: "cannot move to another workspace");
        const string Dep_Sql = "INSERT INTO Deployments(Id,ExternalId,CatalogServiceId,EnvironmentId,ReleaseTrainId,RunId,ReleaseVersion,Strategy,CanarySteps,State,StartedAt,FinishedAt,CreatedAt,UpdatedAt,WorkspaceId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        static object?[] Dep(string id, string ext = "ci-1", string svc = "sv1", string env = "e1", string? train = "t1", string? run = null, string ver = "4.5.0", string strat = "Rolling",
            string? steps = null, string state = "Queued", string? started = null, string? finished = null, string ws = "default") =>
            [id, ext, svc, env, train, run, ver, strat, steps, state, started, finished, Now, Now, ws];
        Check(db7, Dep_Sql, true, "a deployment of a service to an environment for a release", Dep("d1"));
        Check(db7, Dep_Sql, false, "the same external id twice in a workspace", Dep("d2"), "UNIQUE");
        Check(db7, Dep_Sql, true, "the same external id in another workspace", Dep("d2", svc: "sv9", env: "e9", train: "t2", ws: "w2"));
        Check(db7, Dep_Sql, false, "a deployment of another workspace's service", Dep("d3", ext: "ci-3", svc: "sv9"), "service belongs to another workspace");
        Check(db7, Dep_Sql, false, "a deployment to another workspace's environment", Dep("d3", ext: "ci-3", env: "e9"), "environment belongs to another workspace");
        Check(db7, Dep_Sql, false, "a deployment for another workspace's release", Dep("d3", ext: "ci-3", train: "t2"), "train belongs to another workspace");
        Check(db7, Dep_Sql, false, "an unknown strategy", Dep("d3", ext: "ci-3", strat: "BlueGreen"), "CHECK");
        Check(db7, Dep_Sql, false, "canary steps on a rolling deployment", Dep("d3", ext: "ci-3", steps: "[5,50,100]"), "CHECK");
        Check(db7, Dep_Sql, false, "canary steps that are not JSON", Dep("d3", ext: "ci-3", strat: "Canary", steps: "5,50"), "CHECK");
        Check(db7, Dep_Sql, true, "canary steps as a JSON array", Dep("d3", ext: "ci-3", strat: "Canary", steps: "[5,50,100]"));
        Check(db7, Dep_Sql, false, "running without a start time", Dep("d4", ext: "ci-4", state: "Running"), "CHECK");
        Check(db7, Dep_Sql, false, "finished without a finish time", Dep("d4", ext: "ci-4", state: "Successful", started: Now), "CHECK");
        Check(db7, Dep_Sql, false, "a finish time on a queued deployment", Dep("d4", ext: "ci-4", finished: Now), "CHECK");
        Check(db7, "UPDATE Deployments SET TrafficPercent=101 WHERE Id='d1'", false, "traffic over 100 %", expect: "CHECK");
        Check(db7, "UPDATE Deployments SET State='Successful', StartedAt=?, FinishedAt=? WHERE Id='d1'", false, "queued straight to successful", [Now, Now], "Illegal deployment state transition");
        Check(db7, "UPDATE Deployments SET State='Running', StartedAt=? WHERE Id='d1'", true, "queued to running", [Now]);
        Check(db7, "UPDATE Deployments SET State='Paused' WHERE Id='d1'", true, "running to paused");
        Check(db7, "UPDATE Deployments SET State='Successful', FinishedAt=? WHERE Id='d1'", false, "paused straight to successful", [Now], "Illegal deployment state transition");
        Check(db7, "UPDATE Deployments SET State='Running' WHERE Id='d1'", true, "paused back to running");
        Check(db7, "UPDATE Deployments SET State='Successful', FinishedAt=? WHERE Id='d1'", true, "running to successful", [Now]);
        Check(db7, "UPDATE Deployments SET State='Running', FinishedAt=NULL WHERE Id='d1'", false, "successful back to running", expect: "Illegal deployment state transition");
        Check(db7, "UPDATE Deployments SET State='RolledBack' WHERE Id='d1'", true, "successful to rolled back (the finish time stays)");
        Check(db7, "UPDATE Deployments SET State='Failed' WHERE Id='d1'", false, "rolled back is final", expect: "Illegal deployment state transition");
        Check(db7, "UPDATE Deployments SET EnvironmentId='e2' WHERE Id='d1'", false, "a deployment moved to another environment", expect: "keeps its external id, service and environment");
        Check(db7, "UPDATE Deployments SET ReleaseTrainId='t2' WHERE Id='d1'", false, "a deployment linked to another workspace's release", expect: "train belongs to another workspace");
        Exec(db7, "INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r1','t4','Rehearsal',?,'rte')", Now);
        Check(db7, "UPDATE Deployments SET RunId='r1' WHERE Id='d3'", false, "a deployment linked to a run of another release", expect: "run belongs to another train");
        Check(db7, "UPDATE Deployments SET ReleaseTrainId='t4', RunId='r1' WHERE Id='d3'", true, "a deployment linked to a release and its run");
        Check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message,ExternalId) VALUES('d3',?,?,'Info','Canary at 5 %','e-1')", true, "a deployment event", [Now, Now]);
        Check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message,ExternalId) VALUES('d3',?,?,'Info','again','e-1')", false, "an event id twice on a deployment", [Now, Now], "UNIQUE");
        Check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Info','no id')", true, "an event without an id", [Now, Now]);
        Check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Debug','x')", false, "an event level outside the three", [Now, Now], "CHECK");
        Check(db7, "INSERT INTO DeploymentEvents(DeploymentId,OccurredAt,ReceivedAt,Level,Message) VALUES('d3',?,?,'Info','')", false, "an empty event message", [Now, Now], "CHECK");
        Check(db7, "UPDATE DeploymentEvents SET Message='edited' WHERE Id=1", false, "an event edited", expect: "append-only");
        Check(db7, "DELETE FROM Deployments WHERE Id='d3'", true, "deleting a deployment removes its events with it");
        AssertTrue(Count(db7, "SELECT count(*) FROM DeploymentEvents") == 0, "no orphan events");
    }

    /// <summary>Oracle section "Telemetry, deployment control, approvals, audit chain" (REOS-111 to 114): one database, cases in order.</summary>
    [Fact]
    public void Telemetry_control_approvals_and_the_audit_chain()
    {
        using var db8 = fx.Fresh();
        Exec(db8, @"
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
UPDATE ReleaseTrains SET OwnerUserId='rm' WHERE Id='t1';");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct,LatencyP95Ms) VALUES('d1','Canary','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.2,120)", true, "a metric sample");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Canary','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.3)", false, "the same sample twice (deployment, series, time)", expect: "UNIQUE");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Stable','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z',0.1)", true, "the same time in the other series");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z')", false, "a sample with no metric at all", expect: "CHECK");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',120)", false, "an error rate over 100 %", expect: "CHECK");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,LatencyP95Ms) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',-1)", false, "a negative latency", expect: "CHECK");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct) VALUES('d1','Beta','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',1)", false, "a series outside canary and stable", expect: "CHECK");
        Check(db8, "INSERT INTO MetricSamples(DeploymentId,Series,SampledAt,ReceivedAt,ErrorRatePct,WorkspaceId) VALUES('d1','Canary','2026-10-20T14:00:30Z','2026-10-20T14:00:00Z',1,'w2')", false, "a sample filed under another workspace than its deployment", expect: "deployment belongs to another workspace");
        Check(db8, "UPDATE MetricSamples SET WorkspaceId='w2' WHERE Id=1", false, "a sample moved to another workspace", expect: "cannot move to another workspace");
        Check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples,ErrorRateAvgPct,ErrorRateMaxPct) VALUES('d1','Canary','2026-09-01T10:00:00Z',120,0.2,0.9)", true, "an hourly rollup");
        Check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples) VALUES('d1','Canary','2026-09-01T10:00:00Z',1)", false, "a rollup bucket twice", expect: "UNIQUE");
        Check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples) VALUES('d1','Stable','2026-09-01T10:00:00Z',0)", false, "a rollup of no samples", expect: "CHECK");
        Check(db8, "INSERT INTO MetricRollups(DeploymentId,Series,BucketAt,Samples,WorkspaceId) VALUES('d1','Stable','2026-09-01T10:00:00Z',1,'w2')", false, "a rollup filed under another workspace than its deployment", expect: "deployment belongs to another workspace");
        Check(db8, "UPDATE Environments SET ThresholdForSeconds=-1 WHERE Id='e2'", false, "a threshold duration below zero", expect: "CHECK");
        Check(db8, "UPDATE Environments SET CanaryObservationSeconds=5 WHERE Id='e2'", false, "a canary observation window under 30 seconds", expect: "CHECK");
        Check(db8, "UPDATE Environments SET ThresholdForSeconds=120, CanaryObservationSeconds=300 WHERE Id='e2'", true, "a threshold duration and observation window");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b1','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9)", true, "a threshold breach, watching");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b2','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9)", false, "a second open breach of one metric in one series", expect: "UNIQUE");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b3','d1','Canary','LatencyP95',300,120,'2026-10-20T14:00:00Z',410,410)", true, "an open breach of another metric");
        Check(db8, "UPDATE ThresholdBreaches SET ConfirmedAt='2026-10-20T14:02:00Z' WHERE Id='b1'", false, "a breach confirmed without a detection time", expect: "CHECK");
        Check(db8, "UPDATE ThresholdBreaches SET ConfirmedAt='2026-10-20T14:02:00Z', DetectedAt='2026-10-20T14:02:01Z' WHERE Id='b1'", true, "a breach confirmed");
        Check(db8, "UPDATE ThresholdBreaches SET ResolvedAt='2026-10-20T13:00:00Z' WHERE Id='b1'", false, "a breach resolved before it started", expect: "CHECK");
        Check(db8, "UPDATE ThresholdBreaches SET ResolvedAt='2026-10-20T14:05:00Z' WHERE Id='b1'", true, "a breach resolved");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue) VALUES('b2','d1','Canary','ErrorRate',0.5,120,'2026-10-20T14:10:00Z',0.9,0.9)", true, "a new breach once the earlier one is resolved");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue,WorkspaceId) VALUES('b8','d1','Stable','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9,'w2')", false, "a breach filed under another workspace than its deployment", expect: "deployment belongs to another workspace");
        Check(db8, "INSERT INTO ThresholdBreaches(Id,DeploymentId,Series,Metric,ThresholdValue,ForSeconds,StartedAt,PeakValue,LastValue,WorkspaceId) VALUES('b9','d9','Canary','ErrorRate',0.5,120,'2026-10-20T14:00:00Z',0.9,0.9,'w2')", true, "a breach of the other workspace's deployment");
        Check(db8, "UPDATE ThresholdBreaches SET WorkspaceId='w2' WHERE Id='b2'", false, "a breach moved to another workspace", expect: "cannot move to another workspace");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Reason) VALUES('ca1','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','Error rate is climbing')", true, "a manual pause call");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt) VALUES('ca2','d1','Pause','Manual','2026-10-20T14:00:00Z')", false, "a manual call with nobody who asked", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt) VALUES('ca2','d1','Rollback','Automatic','rte','2026-10-20T14:00:00Z')", false, "an automatic call that names a person", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt) VALUES('ca2','d1','Abort','Manual','rte','2026-10-20T14:00:00Z')", false, "a control action outside pause, resume, promote and rollback", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Status,CompletedAt) VALUES('ca2','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','Failed','2026-10-20T14:00:00Z')", false, "a failed call without its error", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,CompletedAt) VALUES('ca2','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", false, "a pending call that has a completion time", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,Status,CompletedAt,ErrorMessage,HttpStatus) VALUES('ca3','d1','Resume','Manual','rte','2026-10-20T14:00:00Z','Failed','2026-10-20T14:00:00Z','HTTP 503',503)", true, "a failed call with its error");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,BreachId) VALUES('ca2','d1','Rollback','Manual','rte','2026-10-20T14:00:00Z','b2')", false, "a breach named on a manual call", expect: "CHECK");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca4','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b2')", true, "an automatic rollback for a breach");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca5','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b2')", false, "a second automatic rollback for the same breach", expect: "UNIQUE");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedAt,BreachId) VALUES('ca5','d1','Rollback','Automatic','2026-10-20T14:00:00Z','b9')", false, "an automatic rollback naming another deployment's breach", expect: "breach belongs to another deployment");
        Check(db8, "INSERT INTO DeploymentControlActions(Id,DeploymentId,Action,Source,RequestedByUserId,RequestedAt,WorkspaceId) VALUES('ca5','d1','Pause','Manual','rte','2026-10-20T14:00:00Z','w2')", false, "a control action filed under another workspace than its deployment", expect: "deployment belongs to another workspace");
        Check(db8, "UPDATE DeploymentControlActions SET WorkspaceId='w2' WHERE Id='ca1'", false, "a control action moved to another workspace", expect: "cannot move to another workspace");
        Check(db8, "UPDATE Deployments SET AutoRollbackArmedAt='2026-10-20T14:00:00Z', StepStartedAt='2026-10-20T14:00:00Z' WHERE Id='d1'", true, "a deployment armed for automatic rollback");
        Exec(db8, @"
INSERT INTO RunbookRuns(Id,ReleaseTrainId,Mode,StartedAt,StartedByUserId) VALUES('r1','t1','Rehearsal','2026-10-20T14:00:00Z','rte');
INSERT INTO StepExecutions(Id,RunId,StepId) VALUES('x1','r1','s1'),('x2','r1','s2');");
        Check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PauseReason='Hold for the incident' WHERE Id='r1'", false, "a run paused with nobody who paused it", expect: "CHECK");
        Check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte' WHERE Id='r1'", false, "a run paused without a reason", expect: "CHECK");
        Check(db8, "UPDATE RunbookRuns SET PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte', PauseReason='Hold for the incident' WHERE Id='r1'", true, "a run paused");
        Check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x1'", false, "a step started in a paused run", expect: "run is paused");
        Check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x2'", false, "a second step started in a paused run", expect: "run is paused");
        Check(db8, "UPDATE StepExecutions SET Status='Skipped', Note='not needed' WHERE Id='x2'", true, "a step skipped in a paused run (not a start)");
        Check(db8, "UPDATE RunbookRuns SET PausedAt=NULL, PausedByUserId=NULL, PauseReason=NULL WHERE Id='r1'", true, "a run resumed");
        Check(db8, "UPDATE StepExecutions SET Status='Running', ActualStartAt='2026-10-20T14:00:00Z', ActorUserId='rte' WHERE Id='x1'", true, "a step started once the run is resumed");
        Check(db8, "UPDATE RunbookRuns SET EndedAt='2026-10-20T14:00:00Z', Outcome='Aborted', PausedAt='2026-10-20T14:00:00Z', PausedByUserId='rte', PauseReason='x' WHERE Id='r1'", false, "a run that has ended and is still paused", expect: "CHECK");
        Exec(db8, @"
INSERT INTO GateWaivers(Id,StageGateId,Reason,RequestedByUserId,RequestedAt) VALUES
 ('wv1','g1','This gate cannot be met before the freeze','gov2','2026-10-20T14:00:00Z'),('wv2','g1','This gate cannot be met before the freeze','rte','2026-10-20T14:00:00Z'),('wv3','g1','This gate cannot be met before the freeze','rte','2026-10-20T14:00:00Z');");
        Check(db8, "UPDATE GateWaivers SET DeclinedByUserId='rm', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='No' WHERE Id='wv2'", false, "a waiver declined by a Release Manager", expect: "declined by a Governance Officer");
        Check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov2', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='Withdrawn' WHERE Id='wv1'", false, "a waiver declined by the person who asked for it", expect: "two distinct people");
        Check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov1', DeclinedAt='2026-10-20T14:00:00Z' WHERE Id='wv2'", false, "a waiver declined without a note", expect: "CHECK");
        Check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov1', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='The risk is not covered' WHERE Id='wv2'", true, "a waiver declined with a note");
        Check(db8, "UPDATE GateWaivers SET ApprovedByUserId='gov1', ApprovedAt='2026-10-20T14:00:00Z' WHERE Id='wv2'", false, "a declined waiver approved", expect: "approved or declined");
        Check(db8, "UPDATE GateWaivers SET ApprovedByUserId='gov1', ApprovedAt='2026-10-20T14:00:00Z' WHERE Id='wv3'", true, "a waiver approved");
        Check(db8, "UPDATE GateWaivers SET DeclinedByUserId='gov2', DeclinedAt='2026-10-20T14:00:00Z', DeclineNote='Changed my mind' WHERE Id='wv3'", false, "an approved waiver declined", expect: "approved or declined");
        Check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al1','Deployment','ControlFailed','fp1','The rollback call failed','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", true, "an alert from the deployment side");
        Check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al2','Audit','IntegrityFailed','fp2','Audit row 5 does not verify','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", true, "an alert from the audit chain");
        Check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al3','Telemetry','RetentionFailed','fp3','Summarising failed','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", true, "an alert from telemetry retention");
        Check(db8, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al4','Pager','ControlFailed','fp4','x','2026-10-20T14:00:00Z','2026-10-20T14:00:00Z')", false, "an alert from a source that does not exist", expect: "CHECK");
        Check(db8, "INSERT INTO ApprovalPolicies(Id,Name,EnvironmentKind,MinRiskTier,RequireGatesCertified,CreatedAt) VALUES('pol1','Production','Production','High',1,'2026-10-20T14:00:00Z')", true, "an approval policy");
        Check(db8, "INSERT INTO ApprovalPolicies(Id,Name,CreatedAt) VALUES('pol2','production','2026-10-20T14:00:00Z')", false, "a policy name twice in a workspace (any case)", expect: "UNIQUE");
        Check(db8, "INSERT INTO ApprovalPolicies(Id,Name,CreatedAt,WorkspaceId) VALUES('pol9','Production','2026-10-20T14:00:00Z','w2')", true, "the same policy name in another workspace");
        Check(db8, "INSERT INTO ApprovalPolicies(Id,Name,EnvironmentKind,CreatedAt) VALUES('pol2','Dev','Dev','2026-10-20T14:00:00Z')", false, "a policy for an environment kind that does not exist", expect: "CHECK");
        Check(db8, "INSERT INTO ApprovalPolicies(Id,Name,MinRiskTier,CreatedAt) VALUES('pol2','Risky','Severe','2026-10-20T14:00:00Z')", false, "a policy for a risk tier that does not exist", expect: "CHECK");
        Check(db8, "UPDATE ApprovalPolicies SET WorkspaceId='w2' WHERE Id='pol1'", false, "a policy moved to another workspace", expect: "cannot move to another workspace");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours,SortOrder) VALUES('rq1','pol1','Security reviewer','Team','tm1',24,1)", true, "a policy seat for a team");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,DueHours,SortOrder) VALUES('rq2','pol1','Release owner','ReleaseOwner',24,2)", true, "a policy seat for the release owner");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours,SortOrder) VALUES('rq3','pol1','SRE approver','WorkspaceRole','RTE',8,3)", true, "a policy seat for a workspace role");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','EU security','Team','tm2')", false, "a policy seat for another workspace's team", expect: "team belongs to another workspace");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','SRE','WorkspaceRole','SRE')", false, "a policy seat for a role that does not exist", expect: "CHECK");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','Owner again','ReleaseOwner','rm')", false, "a release owner seat that names a value", expect: "CHECK");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue,DueHours) VALUES('rq4','pol1','Quick','WorkspaceRole','RTE',0)", false, "a policy seat due in 0 hours", expect: "CHECK");
        Check(db8, "INSERT INTO ApprovalPolicyRequirements(Id,PolicyId,Label,EligibleKind,EligibleValue) VALUES('rq4','pol1','sre approver','WorkspaceRole','RTE')", false, "a seat label twice in a policy (any case)", expect: "UNIQUE");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,Status,RequestedByUserId,RequestedAt,DueAt) VALUES('ap0','t1','e2','Approved','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", false, "an approval that is approved without a decision time", expect: "CHECK");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap1','t1','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", true, "an approval requested for a release and environment");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap2','t1','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", false, "a second open approval for the same release and environment", expect: "UNIQUE");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap2','t1','e1','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", true, "an open approval for the same release in another environment");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap3','t1','e9','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", false, "an approval for another workspace's environment", expect: "environment belongs to another workspace");
        Check(db8, "INSERT INTO Approvals(Id,ReleaseTrainId,EnvironmentId,RequestedByUserId,RequestedAt,DueAt) VALUES('ap3','t2','e2','gov2','2026-10-20T14:00:00Z','2026-10-21T14:00:00Z')", false, "an approval for another workspace's release", expect: "train belongs to another workspace");
        Check(db8, "UPDATE Approvals SET EnvironmentId='e1' WHERE Id='ap1'", false, "an approval moved to another environment", expect: "keeps its release and environment");
        Exec(db8, @"
INSERT INTO ApprovalDecisions(Id,ApprovalId,Label,EligibleKind,EligibleValue,DueAt) VALUES
 ('dc1','ap1','Security reviewer','Team','tm1','2026-10-21T14:00:00Z'),('dc2','ap1','Release owner','ReleaseOwner',NULL,'2026-10-21T14:00:00Z'),
 ('dc3','ap1','SRE approver','WorkspaceRole','RTE','2026-10-20T22:00:00Z'),('dc4','ap1','Second reviewer','Team','tm1','2026-10-21T14:00:00Z');");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", false, "Request changes without a note", expect: "CHECK");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", false, "a decision that names no decider", expect: "Not an eligible approver");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", false, "an approval by a workspace member who does not hold the seat", expect: "Not an eligible approver");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='gov2', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc3'", false, "an approval by the person who requested the change", expect: "you cannot approve a change you requested");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rm', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", false, "the release owner approving a Production seat that is not theirs", expect: "release owner approves only the release owner seat");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rm', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc2'", true, "the release owner approving the release owner seat");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc1'", true, "a team member approving the security seat");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc4'", false, "one person approving a second seat of a Production change", expect: "two seats on a Production change");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='dev', DecidedAt='2026-10-20T14:00:00Z', Note='Changed my mind' WHERE Id='dc1'", false, "a decision changed once made", expect: "A decision is final");
        Check(db8, "UPDATE Approvals SET Status='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='ap1'", false, "an approval approved while seats are open", expect: "Every required approver must approve first");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='ChangesRequested', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z', Note='Rollback plan is missing' WHERE Id='dc3'", true, "Request changes with a note");
        Check(db8, "UPDATE Approvals SET Status='ChangesRequested', Version=Version+1 WHERE Id='ap1'", true, "the approval marked as changes requested");
        Check(db8, "UPDATE ApprovalDecisions SET Decision=NULL, DecidedByUserId=NULL, DecidedAt=NULL, Note=NULL WHERE Id='dc3'", true, "a seat reset for a new round");
        Check(db8, "UPDATE Approvals SET Status='Pending', Round=2 WHERE Id='ap1'", true, "the approval back to pending for the new round");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='gov1', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc4'", true, "a second team member approving the other team seat");
        Check(db8, "UPDATE ApprovalDecisions SET Decision='Approved', DecidedByUserId='rte', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='dc3'", true, "the SRE seat approved by an RTE who did not request it");
        Check(db8, "UPDATE Approvals SET Status='Approved', DecidedAt='2026-10-20T14:00:00Z' WHERE Id='ap1'", true, "the approval approved once every seat has");
        Check(db8, "UPDATE Approvals SET Status='Pending', DecidedAt=NULL WHERE Id='ap1'", false, "an approved approval reopened", expect: "final");
        Check(db8, "UPDATE ApprovalDecisions SET Note='late edit' WHERE Id='dc1'", false, "a decision changed after the approval closed", expect: "The approval is closed");
        Exec(db8, @"
INSERT INTO AuditEvents(OccurredAt,EntityType,EntityId,Action,WorkspaceId) VALUES ('2026-10-20T14:00:00Z','Train','t1','Probe','default'),('2026-10-20T14:00:00Z','Train','t1','Probe2','default');");
        Check(db8, "UPDATE AuditEvents SET Hash=printf('%064d',1) WHERE Action='Probe'", false, "a hash without the previous hash", expect: "append-only");
        Check(db8, "UPDATE AuditEvents SET PrevHash='xyz', Hash=printf('%064d',1) WHERE Action='Probe'", false, "a hash that is not 64 hex characters", expect: "CHECK");
        Check(db8, "UPDATE AuditEvents SET Action='Edited' WHERE Action='Probe'", false, "an audit row edited", expect: "append-only");
        Check(db8, "UPDATE AuditEvents SET Action='Edited', PrevHash=printf('%064d',0), Hash=printf('%064d',1) WHERE Action='Probe'", false, "an audit row edited while it is sealed", expect: "append-only");
        Check(db8, "UPDATE AuditEvents SET PrevHash=printf('%064d',0), Hash=printf('%064d',1) WHERE Action='Probe'", true, "an audit row sealed once");
        Check(db8, "UPDATE AuditEvents SET PrevHash=printf('%064d',0), Hash=printf('%064d',2) WHERE Action='Probe'", false, "a sealed audit row sealed again", expect: "append-only");
        Check(db8, "UPDATE AuditEvents SET PrevHash=NULL, Hash=NULL WHERE Action='Probe'", false, "a sealed audit row's hash cleared", expect: "append-only");
        Check(db8, "DELETE FROM AuditEvents WHERE Action='Probe'", false, "a sealed audit row deleted", expect: "append-only");
        Check(db8, "DELETE FROM AuditEvents WHERE Action='Probe2'", false, "an unsealed audit row deleted", expect: "append-only");
        Check(db8, "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('default',1,printf('%064d',1),1,'2026-10-20T14:00:00Z')", true, "the audit chain's head recorded");
        Check(db8, "INSERT INTO AuditChainHeads(ChainId,LastId,LastHash,SealedCount,SealedAt) VALUES('default',2,printf('%064d',2),2,'2026-10-20T14:00:00Z')", false, "a chain head twice", expect: "UNIQUE");
        Check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Verified' WHERE ChainId='default'", false, "a verification status without its time", expect: "CHECK");
        Check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Maybe', VerifiedAt='2026-10-20T14:00:00Z' WHERE ChainId='default'", false, "a verification status that is neither verified nor failed", expect: "CHECK");
        Check(db8, "UPDATE AuditChainHeads SET VerifiedStatus='Failed', VerifiedAt='2026-10-20T14:00:00Z', FirstBadId=1, FirstBadReason='Row 1 does not verify' WHERE ChainId='default'", true, "a verification recorded");
    }

    /// <summary>REOS-116 (D46, D48): a type on every release once the workspace has types; a Beta type carries a number 1 to 3. Port of the oracle's last section.</summary>
    [Fact]
    public void Release_types_a_type_on_every_release_and_a_Beta_number()
    {
        using var db9 = fx.Fresh();
        Exec(db9, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z'),('w3','NoTypes','notypes','2026-10-20T14:00:00Z')");
        const string T = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseTypeId,BetaNumber,WorkspaceId) VALUES(?,?,'2026-11-30',?,?,?,?,?)";
        Check(db9, T, true, "a release in a workspace with no types needs none yet", ["n1", "x", Now, Now, null, null, "default"]);
        Exec(db9, "INSERT INTO ReleaseTypes(Id,Name,SortOrder,IsBeta) VALUES('tyB','Beta',10,1),('tyC','CERT',20,0),('tyP','Production',40,0)");
        Exec(db9, "INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('tyX','Production','w2')");
        Check(db9, T, false, "a release created without a type once the workspace has types", ["n2", "x", Now, Now, null, null, "default"], "needs a release type");
        Check(db9, T, true, "a release created with the type of its own workspace", ["n3", "x", Now, Now, "tyX", null, "w2"]);
        Check(db9, T, true, "a release in a workspace that still has no types", ["n4", "x", Now, Now, null, null, "w3"]);
        Check(db9, T, true, "a Production release", ["n5", "x", Now, Now, "tyP", null, "default"]);
        Check(db9, T, false, "a Production release with a Beta number", ["n6", "x", Now, Now, "tyP", 2, "default"], "Only a Beta release carries a Beta number");
        Check(db9, T, false, "a Beta release without its number", ["n7", "x", Now, Now, "tyB", null, "default"], "needs its number");
        Check(db9, T, false, "a Beta release numbered 4", ["n8", "x", Now, Now, "tyB", 4, "default"], "CHECK");
        Check(db9, T, false, "a Beta release numbered 0", ["n9", "x", Now, Now, "tyB", 0, "default"], "CHECK");
        Check(db9, T, true, "Beta 1", ["b1", "x", Now, Now, "tyB", 1, "default"]);
        Check(db9, T, true, "Beta 3", ["b3", "x", Now, Now, "tyB", 3, "default"]);
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId=NULL WHERE Id='n5'", false, "a release that loses its type", expect: "cannot lose its release type");
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyC' WHERE Id='b1'", false, "a Beta release changed to CERT with its number kept", expect: "Only a Beta release carries a Beta number");
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyC', BetaNumber=NULL WHERE Id='b1'", true, "a Beta release changed to CERT with the number cleared");
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyB' WHERE Id='b1'", false, "a release changed to Beta without a number", expect: "needs its number");
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyB', BetaNumber=2 WHERE Id='b1'", true, "a release changed to Beta 2");
        Check(db9, "UPDATE ReleaseTrains SET BetaNumber=NULL WHERE Id='b3'", false, "a Beta release's number cleared", expect: "needs its number");
        Check(db9, "UPDATE ReleaseTrains SET BetaNumber=2 WHERE Id='n5'", false, "a number set on a Production release", expect: "Only a Beta release carries a Beta number");
        Check(db9, "UPDATE ReleaseTrains SET Title='renamed' WHERE Id='n1'", true, "a release that predates types edited in another field");
        Check(db9, "UPDATE ReleaseTrains SET ReleaseTypeId='tyP' WHERE Id='n1'", true, "a release that predates types given its type");
        Check(db9, "UPDATE ReleaseTypes SET IsBeta=1 WHERE Id='tyP'", false, "a type in use made a Beta type", expect: "cannot become or stop being a Beta type");
        Check(db9, "UPDATE ReleaseTypes SET IsBeta=0 WHERE Id='tyB'", false, "a Beta type in use stops being one", expect: "cannot become or stop being a Beta type");
        Check(db9, "INSERT INTO ReleaseTypes(Id,Name,IsBeta) VALUES('tyD','Spare',1)", true, "a Beta type with no releases");
        Check(db9, "UPDATE ReleaseTypes SET IsBeta=0 WHERE Id='tyD'", true, "an unused type stops being a Beta type");
        Check(db9, "INSERT INTO ReleaseTypes(Id,Name,IsBeta) VALUES('tyE','Odd',2)", false, "a Beta flag that is not 0 or 1", expect: "CHECK");
    }

    /// <summary>REOS-117 (RT2, D48): a version groups the releases of one product version; one live release per type (and Beta number) in it. Port of the oracle's version section.</summary>
    [Fact]
    public void Versions_link_releases_one_place_per_type_and_stay_in_their_workspace()
    {
        using var db10 = fx.Fresh();
        Exec(db10, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-20T14:00:00Z')");
        Exec(db10, "INSERT INTO ReleaseTypes(Id,Name,SortOrder,IsBeta) VALUES('tyB','Beta',10,1),('tyC','CERT',20,0),('tyP','Production',40,0)");
        Exec(db10, "INSERT INTO ReleaseTypes(Id,Name,WorkspaceId) VALUES('tyX','Production','w2')");
        const string V = "INSERT INTO ReleaseVersions(Id,Name,CreatedAt,WorkspaceId) VALUES(?,?,?,?)";
        Check(db10, V, true, "a version", ["v1", "Orion 5.2", Now, "default"]);
        Check(db10, V, false, "a version name twice in a workspace (any case)", ["v2", "ORION 5.2", Now, "default"], "UNIQUE");
        Check(db10, V, true, "the same version name in another workspace", ["v3", "Orion 5.2", Now, "w2"]);
        Check(db10, V, false, "a blank version name", ["v4", "  ", Now, "default"], "CHECK");
        Check(db10, "UPDATE ReleaseVersions SET WorkspaceId='w2' WHERE Id='v1'", false, "a version moved to another workspace", expect: "cannot move to another workspace");
        const string T = "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseTypeId,BetaNumber,ReleaseVersionId,WorkspaceId,CurrentStatus) VALUES(?,?,'2026-11-30',?,?,?,?,?,?,?)";
        Check(db10, T, true, "Beta 1 of a version", ["r1", "a", Now, Now, "tyB", 1, "v1", "default", "Planning"]);
        Check(db10, T, true, "Beta 2 of the same version", ["r2", "b", Now, Now, "tyB", 2, "v1", "default", "Planning"]);
        Check(db10, T, true, "CERT of the same version", ["r3", "c", Now, Now, "tyC", null, "v1", "default", "Planning"]);
        Check(db10, T, false, "a second Beta 1 in the same version", ["r4", "d", Now, Now, "tyB", 1, "v1", "default", "Planning"], "UNIQUE");
        Check(db10, T, false, "a second CERT in the same version", ["r4", "d", Now, Now, "tyC", null, "v1", "default", "Gated"], "UNIQUE");
        Check(db10, T, true, "a CERT outside any version", ["r5", "e", Now, Now, "tyC", null, null, "default", "Planning"]);
        Check(db10, T, true, "another CERT outside any version", ["r6", "f", Now, Now, "tyC", null, null, "default", "Planning"]);
        Check(db10, T, false, "a release in a version without a type", ["r7", "g", Now, Now, null, null, "v1", "default", "Planning"], "needs a release type");
        Check(db10, T, false, "a release in another workspace's version", ["r8", "h", Now, Now, "tyX", null, "v1", "w2", "Planning"], "version belongs to another workspace");
        Check(db10, "UPDATE ReleaseTrains SET CurrentStatus='Aborted', ActualEndAt=NULL WHERE Id='r3'", true, "a release in a version aborted");
        Check(db10, T, true, "a new CERT once the first one was aborted", ["r9", "i", Now, Now, "tyC", null, "v1", "default", "Planning"]);
        Check(db10, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r5'", false, "a second live CERT linked into the version", expect: "UNIQUE");
        Check(db10, "UPDATE ReleaseTrains SET ReleaseVersionId='v3' WHERE Id='r5'", false, "a release linked to another workspace's version", expect: "version belongs to another workspace");
        Check(db10, "UPDATE ReleaseTrains SET ReleaseVersionId=NULL WHERE Id='r2'", true, "a release unlinked from its version");
        Check(db10, "UPDATE ReleaseTrains SET BetaNumber=1 WHERE Id='r2'", true, "a Beta release renumbered while outside a version");
        Check(db10, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r2'", false, "a release linked into a place a live release holds", expect: "UNIQUE");
        Check(db10, "UPDATE ReleaseTrains SET BetaNumber=3 WHERE Id='r2'", true, "a release given a free number");
        Check(db10, "UPDATE ReleaseTrains SET ReleaseVersionId='v1' WHERE Id='r2'", true, "a release linked into a free place");
        Check(db10, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,ReleaseVersionId) VALUES('r10','j','2026-11-30',?,?,'v1')", false, "a release linked to a version at insert without a type", [Now, Now], "needs a release type");
    }

    /// <summary>REOS-122 (RT7): template tasks and milestones, versions, the approver is not the author, locked Compliance gates, milestone offsets. Port of the oracle's template governance section.</summary>
    [Fact]
    public void Template_governance_tasks_milestones_versions_separation_of_duties_and_locked_gates()
    {
        using var db12 = fx.Fresh();
        Exec(db12, $@"
INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{Now}');
INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops');
INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tmx','euops','EU Ops','w2');
INSERT INTO TrainTemplates(Id,Name,CreatedByUserId,LastEditedByUserId) VALUES('v1','Monthly','rte','rte');
INSERT INTO TemplateGates(Id,TemplateId,GateName,GateClass,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES
  ('v1g1','v1','Code Freeze','Standard',1,5,'Gated'),('v1g2','v1','Compliance Sign-off','Compliance',2,2,'Executing');
INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('v1k1','v1','v1g2','SOX evidence uploaded',1);");
        const string A = "UPDATE TrainTemplates SET Status='Approved', ApprovedByUserId=?, ApprovedAt=? WHERE Id=?";
        Check(db12, A, false, "the author approves their own template", ["rte", Now, "v1"], "author of a template cannot approve it");
        Exec(db12, "UPDATE TrainTemplates SET LastEditedByUserId='rm' WHERE Id='v1'");
        Check(db12, A, false, "the person who last changed the content approves it", ["rm", Now, "v1"], "author of a template cannot approve it");
        Exec(db12, "UPDATE TrainTemplates SET LastEditedByUserId='rte' WHERE Id='v1'");
        Check(db12, A, true, "a Release Manager other than the author approves it", ["rm", Now, "v1"]);
        Check(db12, "INSERT INTO TrainTemplates(Id,Name,Status,ApprovedByUserId,ApprovedAt,CreatedByUserId) VALUES('vx','Other','Approved','rte',?, 'rte')", false, "a template inserted already approved by its author", [Now], "author of a template cannot approve it");
        Check(db12, "INSERT INTO TrainTemplates(Id,Name,Status,ApprovedByUserId,ApprovedAt) VALUES('vy','Seeded','Approved','rte',?)", true, "an approved template with no recorded author (made before RT7)", [Now]);

        const string V2 = "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,CreatedByUserId,LastEditedByUserId) VALUES(?,?,?,?,'rm','rm')";
        Check(db12, V2, true, "a new version keeps the name with the next version number", ["v2", "Monthly", 2, "v1"]);
        Check(db12, V2, false, "a second version 2 of the same name", ["v2b", "Monthly", 2, "v1"], "UNIQUE");
        Check(db12, V2, false, "version 0", ["v0", "Monthly", 0, "v1"], "CHECK");
        Check(db12, "UPDATE TrainTemplates SET SupersedesTemplateId='v2' WHERE Id='v2'", false, "a template that supersedes itself", expect: "CHECK");
        Exec(db12, "INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('wx','Monthly','w2')");
        Check(db12, "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,WorkspaceId) VALUES('wy','Monthly',2,'wx','w2')", true, "a version that supersedes one in its own workspace");
        Check(db12, "INSERT INTO TrainTemplates(Id,Name,VersionNo,SupersedesTemplateId,WorkspaceId) VALUES('wz','Other',2,'v1','w2')", false, "a version that supersedes a template of another workspace", expect: "previous version belongs to another workspace");
        Check(db12, "UPDATE TrainTemplates SET SupersedesTemplateId='wx' WHERE Id='v2'", false, "a version moved to supersede another workspace's template", expect: "previous version belongs to another workspace");
        Check(db12, "INSERT INTO TrainTemplates(Id,Name,WorkspaceId) VALUES('wm','Monthly','w2')", false, "the same name and version twice in a workspace", expect: "UNIQUE");
        Exec(db12, @"
INSERT INTO TemplateGates(Id,TemplateId,GateName,GateClass,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES
  ('v2g1','v2','Code Freeze','Standard',1,4,'Gated'),('v2g2','v2','Compliance Sign-off','Compliance',2,2,'Executing');
INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('v2k1','v2','v2g2','SOX evidence uploaded',1);");

        const string K = "INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,OwnerTeamId,SequenceOrder) VALUES(?,?,?,?,?,?)";
        Check(db12, K, true, "a template task on a gate of its template", ["k2", "v1", "v1g1", "Tag repos", "tm1", 1]);
        Check(db12, K, false, "a second task at the same place on the gate", ["k3", "v1", "v1g1", "Tag repos again", null, 1], "UNIQUE");
        Check(db12, K, false, "a task on a gate of another template", ["k4", "v1", "v2g1", "Elsewhere", null, 5], "gate belongs to another template");
        Check(db12, K, false, "a task owned by another workspace's team", ["k5", "v1", "v1g1", "Foreign", "tmx", 6], "team belongs to another workspace");
        Check(db12, K, false, "a blank task description", ["k6", "v1", "v1g1", "   ", null, 7], "CHECK");
        Check(db12, K, false, "a task description over 500 characters", ["k7", "v1", "v1g1", new string('x', 501), null, 8], "CHECK");
        Check(db12, "UPDATE TemplateTasks SET TemplateGateId='v2g1' WHERE Id='k2'", false, "a task moved to a gate of another template", expect: "gate belongs to another template");
        Exec(db12, "INSERT INTO TrainTemplates(Id,Name) VALUES('del','To delete')");
        Exec(db12, "INSERT INTO TemplateGates(Id,TemplateId,GateName,SequenceOrder,OffsetDays,RequiredBeforeStatus) VALUES('delg','del','G',1,1,'Gated')");
        Exec(db12, "INSERT INTO TemplateTasks(Id,TemplateId,TemplateGateId,TaskDescription,SequenceOrder) VALUES('delk','del','delg','t',1)");
        Exec(db12, "DELETE FROM TemplateGates WHERE Id='delg'");
        AssertTrue((long)Rows(db12, "SELECT COUNT(*) FROM TemplateTasks WHERE Id='delk'").Single()[0]! == 0, "deleting a template gate removes its tasks");

        const string M = "INSERT INTO TemplateMilestones(Id,TemplateId,Name,OffsetDays,OwnerTeamId,SequenceOrder) VALUES(?,?,?,?,?,?)";
        Check(db12, M, true, "a template milestone 14 days before the target", ["m1", "v1", "Code complete", -14, "tm1", 1]);
        Check(db12, M, true, "a template milestone after the target", ["m2", "v1", "Hypercare exit", 7, null, 2]);
        Check(db12, M, false, "a milestone at the same place twice", ["m3", "v1", "Again", -3, null, 1], "UNIQUE");
        Check(db12, M, false, "an offset over a year", ["m4", "v1", "Far", -366, null, 3], "CHECK");
        Check(db12, M, false, "a blank milestone name", ["m5", "v1", " ", -3, null, 4], "CHECK");
        Check(db12, M, false, "a milestone owned by another workspace's team", ["m6", "v1", "Foreign", -3, "tmx", 5], "team belongs to another workspace");
        Check(db12, "UPDATE TemplateMilestones SET OwnerTeamId='tmx' WHERE Id='m1'", false, "a milestone given another workspace's team", expect: "team belongs to another workspace");
        Exec(db12, "DELETE FROM TrainTemplates WHERE Id='del'");
        AssertTrue((long)Rows(db12, "SELECT COUNT(*) FROM TemplateTasks WHERE TemplateId='del'").Single()[0]! == 0, "deleting a template removes its tasks and milestones");

        const string TM = "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn,OwnerTeamId,OffsetDays) VALUES(?,'t1',?,?,?,?)";
        Check(db12, TM, true, "a release milestone with an offset from the target", ["rm1", "Code complete", "2026-10-16", "tm1", -14]);
        Check(db12, TM, true, "a release milestone with a fixed date (no offset)", ["rm2", "UAT", "2026-10-21", null, null]);
        Check(db12, TM, false, "a release milestone offset over a year", ["rm3", "Far", "2026-10-21", null, 400], "CHECK");

        Exec(db12, "UPDATE ReleaseTrains SET TemplateId='v1' WHERE Id='t1'");
        Exec(db12, $"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','Plain','2026-11-30','{Now}','{Now}')");
        const string G = "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,TemplateLocked) VALUES(?,?,?,?,?,2,'2026-10-28','Executing','gov1',?)";
        Check(db12, G, true, "a Compliance gate from the template, locked", ["lg1", "t1", "Compliance from template", "Compliance", 10, 1]);
        Check(db12, G, false, "a locked Standard gate", ["lg2", "t1", "Standard locked", "Standard", 11, 1], "CHECK");
        Check(db12, G, false, "a locked gate on a release made without a template", ["lg3", "t2", "No template", "Compliance", 1, 1], "Only a gate of a release made from a template");
        Check(db12, G, true, "a Compliance gate a planner added, not locked", ["lg4", "t1", "Added by a planner", "Compliance", 12, 0]);
        Check(db12, "UPDATE StageGates SET GateClass='Standard' WHERE Id='lg1'", false, "a locked Compliance gate downgraded", expect: "cannot be downgraded or unlocked");
        Check(db12, "UPDATE StageGates SET TemplateLocked=0 WHERE Id='lg1'", false, "a locked gate unlocked", expect: "cannot be downgraded or unlocked");
        Check(db12, "DELETE FROM StageGates WHERE Id='lg1'", false, "a locked Compliance gate removed", expect: "cannot be removed");
        Check(db12, "UPDATE StageGates SET OwnerUserId='gov2', Version=2 WHERE Id='lg1'", true, "a locked gate given another owner");
        Check(db12, "UPDATE StageGates SET OffsetDays=3, DueOn='2026-10-27' WHERE Id='lg1'", true, "a locked gate moved to another day");
        Check(db12, "UPDATE StageGates SET GateClass='Standard' WHERE Id='lg4'", true, "an unlocked Compliance gate downgraded");
        Check(db12, "DELETE FROM StageGates WHERE Id='lg4'", true, "an unlocked gate removed");
        Exec(db12, "DELETE FROM ReleaseTrains WHERE Id='t1'");
        AssertTrue((long)Rows(db12, "SELECT COUNT(*) FROM StageGates WHERE ReleaseTrainId='t1'").Single()[0]! == 0, "deleting a release removes its locked gates too");
    }

    // REOS-164 (D61): the outbound webhook tables, ported from tests/reference/test_schema.py.
    [Fact]
    public void Outbound_webhooks_subscriptions_deliveries_attempts_and_their_rules()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu',?)", Now);
        var h = (char c) => new string(c, 64);
        const string WS = "INSERT INTO WebhookSubscriptions(Id,Name,ProtectedUrl,UrlHmac,Host,EventTypes,CreatedByUserId,CreatedAt,WorkspaceId) VALUES(?,'CI','CfDJ8x',?,'hooks.example.com',?,'rte',?,?)";
        Check(db, WS, true, "a subscription to two events", ["ws1", h('a'), "release.created,gate.failed", Now, "default"]);
        Check(db, WS, false, "the same address twice in one workspace", ["ws2", h('a'), "*", Now, "default"], "UNIQUE");
        Check(db, WS, true, "the same address in another workspace, for every event", ["ws2", h('a'), "*", Now, "w2"]);
        Check(db, WS, false, "an address hash that is not 64 hex characters", ["ws3", "nothex", "*", Now, "default"], "CHECK");
        Check(db, WS, false, "an event name with capitals", ["ws3", h('b'), "Release.Created", Now, "default"], "CHECK");
        Check(db, WS, false, "an event list with a trailing comma", ["ws3", h('b'), "release.created,", Now, "default"], "CHECK");
        Check(db, "UPDATE WebhookSubscriptions SET Status='Gone' WHERE Id='ws1'", false, "a status outside Active and Paused", expect: "CHECK");
        Check(db, "UPDATE WebhookSubscriptions SET WorkspaceId='w2' WHERE Id='ws1'", false, "a subscription moved to another workspace", expect: "cannot move to another workspace");
        const string WD = "INSERT INTO WebhookDeliveries(Id,SubscriptionId,EventId,EventType,PayloadJson,Status,NextAttemptAt,DeliveredAt,FinishedAt,CreatedAt,WorkspaceId) VALUES(?,?,'ev1','release.created','{}',?,?,?,?,?,?)";
        Check(db, WD, true, "a pending delivery with its next attempt time", ["d1", "ws1", "Pending", "2026-10-21T14:00:00Z", null, null, Now, "default"]);
        Check(db, WD, false, "a pending delivery without a next attempt time", ["d2", "ws1", "Pending", null, null, null, Now, "default"], "CHECK");
        Check(db, WD, true, "a delivered delivery with its time", ["d2", "ws1", "Delivered", null, "2026-10-21T14:00:00Z", "2026-10-21T14:00:00Z", Now, "default"]);
        Check(db, WD, false, "a delivered delivery without DeliveredAt", ["d3", "ws1", "Delivered", null, null, "2026-10-21T14:00:00Z", Now, "default"], "CHECK");
        Check(db, WD, true, "a dead letter with its finish time", ["d3", "ws1", "DeadLetter", null, null, "2026-10-21T14:00:00Z", Now, "default"]);
        Check(db, WD, false, "a delivery for another workspace's subscription", ["d4", "ws2", "Pending", "2026-10-21T14:00:00Z", null, null, Now, "default"], "belongs to another workspace");
        Check(db, "UPDATE WebhookDeliveries SET Status='Pending', NextAttemptAt='2026-10-21T15:00:00Z', FinishedAt=NULL WHERE Id='d3'", false, "a dead letter put back to pending", expect: "replay it");
        Check(db, "UPDATE WebhookDeliveries SET Status='Delivered', NextAttemptAt=NULL, DeliveredAt='2026-10-21T14:05:00Z', FinishedAt='2026-10-21T14:05:00Z' WHERE Id='d1'", true, "a pending delivery becomes delivered");
        const string WA = "INSERT INTO WebhookDeliveryAttempts(Id,DeliveryId,AttemptNo,AttemptedAt,StatusCode,DurationMs,WorkspaceId) VALUES(?,?,?,?,?,12,?)";
        Check(db, WA, true, "an attempt that got a 500", ["a1", "d1", 1, Now, 500, "default"]);
        Check(db, WA, false, "attempt 1 twice for one delivery", ["a2", "d1", 1, Now, null, "default"], "UNIQUE");
        Check(db, WA, false, "attempt number 0", ["a2", "d1", 0, Now, null, "default"], "CHECK");
        Check(db, WA, false, "an attempt filed under another workspace than its delivery", ["a3", "d1", 3, Now, 200, "w2"], "belongs to another workspace");
        Check(db, "UPDATE WebhookDeliveryAttempts SET WorkspaceId='w2' WHERE Id='a1'", false, "an attempt moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "DELETE FROM WebhookSubscriptions WHERE Id='ws1'", true, "deleting a subscription removes its deliveries and their attempts");
        AssertTrue((long)Rows(db, "SELECT (SELECT COUNT(*) FROM WebhookDeliveries WHERE SubscriptionId='ws1') + (SELECT COUNT(*) FROM WebhookDeliveryAttempts)").Single()[0]! == 0, "no delivery or attempt outlives its subscription");
    }

    // >>> UPGRADE 021 (REOS-166, D61): the inbound webhook tables, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Inbound_webhooks_endpoints_deliveries_and_their_rules()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu',?)", Now);
        const string IE = "INSERT INTO InboundWebhookEndpoints(Id,WorkspaceId,Name,Source,Status,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,'rte',?)";
        Check(db, IE, true, "a GitHub endpoint", ["ie1", "default", "GitHub main", "GitHub", "Active", Now]);
        Check(db, IE, true, "the same name in another workspace", ["ie2", "w2", "GitHub main", "GitHub", "Active", Now]);
        Check(db, IE, false, "the same name twice in a workspace", ["ie3", "default", "GitHub main", "Jenkins", "Active", Now], "UNIQUE");
        Check(db, IE, false, "a source outside the five", ["ie3", "default", "Other", "GitLab", "Active", Now], "CHECK");
        Check(db, IE, true, "a Jira endpoint (UPGRADE 022)", ["ie4", "default", "Jira Cloud", "Jira", "Active", Now]);
        Check(db, IE, false, "a status outside Active and Paused", ["ie3", "default", "Other", "Jenkins", "Deleted", Now], "CHECK");
        Check(db, "UPDATE InboundWebhookEndpoints SET WorkspaceId='w2' WHERE Id='ie1'", false, "an endpoint moved to another workspace", expect: "cannot move to another workspace");
        const string ID = "INSERT INTO InboundWebhookDeliveries(Id,EndpointId,WorkspaceId,SenderDeliveryId,EventType,BodySha256,BodyBytes,PayloadJson,Status,Outcome,ErrorGuard,ErrorMessage,ReceivedAt,ProcessedAt) VALUES(?,?,?,?,'deployment_status',?,10,?,?,?,?,?,?,?)";
        var h = new string('a', 64);
        Check(db, ID, true, "a processed delivery", ["x1", "ie1", "default", "d1", h, null, "Processed", "Deployment gh-1: Created", null, null, Now, Now]);
        Check(db, ID, false, "the same sender delivery id twice on one endpoint", ["x2", "ie1", "default", "d1", h, null, "Processed", null, null, null, Now, Now], "UNIQUE");
        Check(db, ID, true, "the same sender delivery id on another endpoint", ["x3", "ie2", "w2", "d1", h, null, "Processed", null, null, null, Now, Now]);
        Check(db, ID, false, "a delivery stored under another workspace than its endpoint", ["x4", "ie1", "w2", "d4", h, null, "Processed", null, null, null, Now, Now], "belongs to another workspace");
        Check(db, ID, false, "a body hash that is not 64 hex characters", ["x5", "ie1", "default", "d5", "zz", null, "Processed", null, null, null, Now, Now], "CHECK");
        Check(db, ID, false, "a processed delivery that keeps its body", ["x5", "ie1", "default", "d5", h, "{}", "Processed", null, null, null, Now, Now], "CHECK");
        Check(db, ID, false, "a dead letter without a reason", ["x5", "ie1", "default", "d5", h, "{}", "DeadLetter", null, null, null, Now, null], "CHECK");
        Check(db, ID, true, "a dead letter keeps its body and reason", ["x6", "ie1", "default", "d6", h, "{\"a\":1}", "DeadLetter", null, "UnknownService", "No service with that key", Now, null]);
        Check(db, "UPDATE InboundWebhookDeliveries SET BodySha256=? WHERE Id='x6'", false, "a received body hash rewritten", [new string('b', 64)], "received webhook event does not change");
        Check(db, "UPDATE InboundWebhookDeliveries SET EndpointId='ie2' WHERE Id='x6'", false, "a delivery moved to another endpoint", expect: "cannot move to another workspace");
        Check(db, "UPDATE InboundWebhookDeliveries SET Status='Processed', PayloadJson=NULL, ErrorGuard=NULL, ErrorMessage=NULL, ProcessedAt=? WHERE Id='x6'", true, "a dead letter is processed on retry", [Now]);
        Check(db, "UPDATE InboundWebhookDeliveries SET Status='DeadLetter', ErrorMessage='x', ProcessedAt=NULL WHERE Id='x6'", false, "a processed delivery sent back to dead letter", expect: "does not change state again");
        Check(db, "DELETE FROM InboundWebhookEndpoints WHERE Id='ie2'", true, "deleting an endpoint removes its delivery record");
        AssertTrue((long)Rows(db, "SELECT COUNT(*) FROM InboundWebhookDeliveries WHERE EndpointId='ie2'").Single()[0]! == 0, "no delivery outlives its endpoint");
    }
    // <<< UPGRADE 021 <<<

    // >>> UPGRADE 022 (REOS-168, D61): Jira write-back, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Jira_writeback_settings_queue_and_the_rules_that_keep_it_off_until_asked()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu',?)", Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30',?,?,'w2')", Now, Now);
        var h = new string('a', 64); var h2 = new string('b', 64);
        const string WB = "INSERT INTO JiraWritebacks(Id,WorkspaceId,ReleaseTrainId,IssueKey,Kind,DesiredValue,DesiredHash,Status,ApprovedByUserId,ApprovedAt,AppliedHash,AppliedAt,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Row(string id, string issue = "PAY-1", string kind = "Comment", string status = "Pending", string? by = null, string? at = null, string train = "t1", string? applied = null, string? appliedAt = null, string hash = "") =>
            [id, train == "tw2" ? "w2" : "default", train, issue, kind, "hello", hash == "" ? h : hash, status, by, at, applied, appliedAt, Now];

        Check(db, "INSERT INTO JiraWritebackSettings(WorkspaceId) VALUES('default')", true, "a settings row");
        AssertTrue(Rows(db, "SELECT WriteEnabled, RequireApproval, WriteStatus, WriteFixVersion, WriteComment FROM JiraWritebackSettings").Single().SequenceEqual(new object?[] { 0L, 1L, 1L, 1L, 1L }), "the defaults: write-back OFF, approval required, all three writes on");
        Check(db, "INSERT INTO JiraWritebackSettings(WorkspaceId,WriteEnabled) VALUES('w2',1)", false, "write-back on without who and when", expect: "CHECK");
        Check(db, "UPDATE JiraWritebackSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", false, "settings moved to another workspace", expect: "cannot move to another workspace");
        Check(db, WB, true, "a write-back queued Pending", Row("w1"));
        Check(db, WB, false, "the same issue and kind twice for one release", Row("w2"), "UNIQUE");
        Check(db, WB, true, "the same issue with another kind", Row("w3", kind: "Status"));
        Check(db, WB, false, "an issue key that is not a key", Row("w4", issue: "pay 1"), "CHECK");
        Check(db, WB, false, "a kind outside the three", Row("w4", kind: "Transition"), "CHECK");
        Check(db, WB, false, "Pending but already approved", Row("w4", issue: "PAY-4", by: "rte", at: Now), "CHECK");
        Check(db, WB, false, "Approved without an approval time", Row("w4", issue: "PAY-4", status: "Approved", by: "rte"), "CHECK");
        Check(db, WB, false, "Applied with another hash than the desired one", Row("w4", issue: "PAY-4", status: "Applied", by: "rte", at: Now, applied: h2, appliedAt: Now), "CHECK");
        Check(db, WB, false, "a write-back for a release of another workspace", Row("w4", issue: "PAY-4", train: "t1") is var r1 ? [r1[0], "w2", .. r1[2..]] : r1, "belongs to another workspace");
        Check(db, "UPDATE JiraWritebacks SET IssueKey='PAY-9' WHERE Id='w1'", false, "a write-back's issue changed", expect: "keeps its release, its issue and its kind");
        Check(db, "UPDATE JiraWritebacks SET WorkspaceId='w2' WHERE Id='w1'", false, "a write-back moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "UPDATE JiraWritebacks SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='w1'", true, "a person approves a write-back", [Now]);
        Check(db, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w1'", false, "applied while write-back is OFF", [Now], "switched off");
        Exec(db, "UPDATE JiraWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", Now);
        Check(db, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w3'", false, "applied without ever being approved", [Now], "only after it was approved");
        Check(db, "UPDATE JiraWritebacks SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='w1'", true, "an approved write-back applied once write-back is ON", [Now]);
        Check(db, "UPDATE JiraWritebacks SET Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='later' WHERE Id='w1'", true, "a new desired value starts Pending again", [h2]);
        Check(db, "UPDATE JiraWritebacks SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='w1'", false, "approved with no person while approval is required", [Now], "requires a person to approve");
        Check(db, WB, false, "queued Approved without a person while approval is required", Row("w5", issue: "PAY-5", status: "Approved", at: Now), "requires a person to approve");
        Exec(db, "UPDATE JiraWritebackSettings SET RequireApproval=0 WHERE WorkspaceId='default'");
        Check(db, WB, true, "queued Approved with no person once approval is switched off", Row("w5", issue: "PAY-5", status: "Approved", at: Now));
        Check(db, "DELETE FROM ReleaseTrains WHERE Id='tw2'", true, "deleting a release removes its write-backs");
    }
    // <<< UPGRADE 022 <<<

    // >>> UPGRADE 023 (REOS-214, D61): the executive weekly digest, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Executive_digest_settings_recipients_and_the_send_log_with_the_rules_that_keep_it_off_until_asked()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?),('w3','APAC','apac',?)", Now, Now);
        Exec(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE',?),('w3','rte','RTE',?)", Now, Now);
        Exec(db, "INSERT INTO ExecDigestRecipients(Id,WorkspaceId,UserId,Address,CreatedByUserId,CreatedAt) VALUES('r0','w2',NULL,'board@example.com','rte',?)", Now);   // w2 has someone to send to, so the CHECKs below are reached
        const string EDS = "INSERT INTO ExecDigestSettings(WorkspaceId,Enabled,Scope,WeekDay,SendTime,ZoneId,Subject,SenderUserId,EnabledAt) VALUES(?,?,?,?,?,?,?,?,?)";
        const string ER = "INSERT INTO ExecDigestRecipients(Id,WorkspaceId,UserId,Address,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?)";
        const string ES = "INSERT INTO ExecDigestSends(Id,WorkspaceId,PeriodKey,Kind,Status,Scope,SenderUserId,CreatedAt,NextAttemptAt,FinishedAt,BodyHash,BodyText,BodyHtml,Subject,RecipientCount,ScopeWorkspaceIds) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        Check(db, EDS, true, "a settings row, switched off", ["default", 0, "Workspace", 1, "08:00", "America/Chicago", "Weekly release status", "rte", null]);
        AssertTrue(Rows(db, "SELECT Enabled, Scope, WeekDay, SendTime FROM ExecDigestSettings").Single().SequenceEqual(new object?[] { 0L, "Workspace", 1L, "08:00" }), "the stored values: off, Monday 08:00");
        Check(db, EDS, false, "a second settings row for one workspace", ["default", 0, "Workspace", 1, "08:00", "UTC", "X", "rte", null], "UNIQUE");
        Check(db, EDS, false, "switched on without a switch-on time", ["w2", 1, "Workspace", 1, "08:00", "UTC", "X", "rte", null], "CHECK");
        Check(db, EDS, false, "a switch-on time while off", ["w2", 0, "Workspace", 1, "08:00", "UTC", "X", "rte", Now], "CHECK");
        Check(db, EDS, false, "a scope outside the two", ["w2", 0, "Everything", 1, "08:00", "UTC", "X", "rte", null], "CHECK");
        Check(db, EDS, false, "a weekday of 7", ["w2", 0, "Workspace", 7, "08:00", "UTC", "X", "rte", null], "CHECK");
        Check(db, EDS, false, "a time that is not HH:MM", ["w2", 0, "Workspace", 1, "8:00", "UTC", "X", "rte", null], "CHECK");
        Check(db, EDS, false, "a time of 24:00", ["w2", 0, "Workspace", 1, "24:00", "UTC", "X", "rte", null], "CHECK");
        Check(db, EDS, false, "a blank subject", ["w2", 0, "Workspace", 1, "08:00", "UTC", "   ", "rte", null], "CHECK");
        Check(db, EDS, false, "a sender who is not a member of the workspace", ["w2", 0, "Workspace", 1, "08:00", "UTC", "X", "rm", null], "not a member");
        Check(db, EDS, false, "switched on at creation with nobody to send to", ["w3", 1, "Workspace", 1, "08:00", "UTC", "X", "rte", Now], "at least one recipient");
        Check(db, "UPDATE ExecDigestSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", false, "settings moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "UPDATE ExecDigestSettings SET SenderUserId='dev' WHERE WorkspaceId='default'", true, "the sender changed to another member");
        Check(db, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", false, "switched on with nobody to send to", [Now], "at least one recipient");
        Check(db, ER, true, "a recipient who is a person of the workspace", ["r1", "default", "rm", null, "rte", Now]);
        Check(db, ER, true, "a recipient who is an outside address", ["r2", "default", null, "ceo@example.com", "rte", Now]);
        Check(db, ER, false, "the same person twice", ["r3", "default", "rm", null, "rte", Now], "UNIQUE");
        Check(db, ER, false, "the same address twice, in other capitals", ["r3", "default", null, "CEO@example.com", "rte", Now], "UNIQUE");
        Check(db, ER, false, "both a person and an address", ["r3", "default", "dev", "a@example.com", "rte", Now], "CHECK");
        Check(db, ER, false, "neither a person nor an address", ["r3", "default", null, null, "rte", Now], "CHECK");
        Check(db, ER, false, "an address with a space", ["r3", "default", null, "a b@example.com", "rte", Now], "CHECK");
        Check(db, ER, false, "a person who is not a member of the workspace", ["r3", "w2", "rm", null, "rte", Now], "not a member of this workspace");
        Check(db, "UPDATE ExecDigestRecipients SET Address='other@example.com' WHERE Id='r2'", false, "a recipient's address changed", expect: "keeps their person or address");
        Check(db, "UPDATE ExecDigestRecipients SET WorkspaceId='w2' WHERE Id='r1'", false, "a recipient moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "UPDATE ExecDigestRecipients SET UnsubscribedAt=? WHERE Id='r2'", true, "a recipient unsubscribes", [Now]);
        Check(db, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", true, "switched on once there is a recipient who has not unsubscribed", [Now]);
        Check(db, "UPDATE ExecDigestSettings SET Enabled=0, EnabledAt=NULL WHERE WorkspaceId='default'", true, "switched off");
        Exec(db, "UPDATE ExecDigestRecipients SET UnsubscribedAt=? WHERE Id='r1'", Now);
        Check(db, "UPDATE ExecDigestSettings SET Enabled=1, EnabledAt=? WHERE WorkspaceId='default'", false, "switched on when every recipient has unsubscribed", [Now], "at least one recipient");
        var hash = new string('c', 64);
        Check(db, ES, true, "a scheduled send claimed (Pending, with a lease time)", ["s1", "default", "schedule:2026-12-07T14:00:00Z", "Schedule", "Pending", "Workspace", "rte", Now, Now, null, null, null, null, null, null, null]);
        Check(db, ES, false, "the same period claimed twice in one workspace (the exactly-once claim)", ["s2", "default", "schedule:2026-12-07T14:00:00Z", "Schedule", "Pending", "Workspace", "rte", Now, Now, null, null, null, null, null, null, null], "UNIQUE");
        Check(db, ES, true, "the same period in another workspace", ["s3", "w2", "schedule:2026-12-07T14:00:00Z", "Schedule", "Pending", "Workspace", "rte", Now, Now, null, null, null, null, null, null, null]);
        Check(db, ES, false, "Pending with no lease time", ["s4", "default", "manual:s4", "Manual", "Pending", "Workspace", "rte", Now, null, null, null, null, null, null, null, null], "CHECK");
        Check(db, ES, false, "Queued without its stored copy", ["s4", "default", "manual:s4", "Manual", "Queued", "Workspace", "rte", Now, null, Now, null, null, null, null, 3, "[\"default\"]"], "CHECK");
        Check(db, ES, false, "a body hash that is not 64 hex", ["s4", "default", "manual:s4", "Manual", "Queued", "Workspace", "rte", Now, null, Now, "zz", "t", "h", "s", 3, "[\"default\"]"], "CHECK");
        Check(db, "UPDATE ExecDigestSends SET PeriodKey='schedule:2026-12-14T14:00:00Z' WHERE Id='s1'", false, "a send's period changed", expect: "keeps its period");
        Check(db, "UPDATE ExecDigestSends SET WorkspaceId='w2' WHERE Id='s1'", false, "a send moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "UPDATE ExecDigestSends SET Status='Queued', NextAttemptAt=NULL, FinishedAt=?, BodyHash=?, BodyText='t', BodyHtml='<p>h</p>', Subject='s', RecipientCount=3, ScopeWorkspaceIds='[\"default\"]' WHERE Id='s1'", true, "a built digest is Queued with its copy", [Now, hash]);
        Check(db, "UPDATE ExecDigestSends SET BodyHtml='<p>other</p>' WHERE Id='s1'", false, "the stored copy changed", expect: "does not change");
        Check(db, "UPDATE ExecDigestSends SET Status='Failed' WHERE Id='s1'", false, "a finished send changing state", expect: "does not change state again");
        Check(db, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,EntityType,EntityId,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo1','ceo@example.com','ExecDigest','S','T','<p>H</p>','ExecDigestSend','s1','execdigest:s1:r2','Pending',?,?)", true, "a digest copy in the email outbox (the ExecDigest category)", [Now, Now]);
        Check(db, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,CreatedAt) VALUES('eo2','ceo@example.com','MonthlyDigest','S','T','<p>H</p>','Pending',?,?)", false, "a category outside the list is still refused", [Now, Now], "CHECK");
        Check(db, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo3','ceo@example.com','ExecDigest','S','T','<p>H</p>','execdigest:s1:r2','Pending',?,?)", false, "the same digest copy queued twice (the outbox dedup key)", [Now, Now], "UNIQUE");
    }
    // <<< UPGRADE 023 <<<

    // >>> UPGRADE 024 (REOS-216): milestone dependencies, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Milestone_dependencies_stay_in_one_workspace_never_loop_and_keep_their_two_milestones()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30',?,?)", Now, Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30',?,?,'w2')", Now, Now);
        Exec(db, "INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn) VALUES('ma','t1','Code complete','2026-10-10'),('mb','t1','UAT sign-off','2026-10-20'),('mc','t2','Cert ready','2026-11-10'),('md','t1','Docs','2026-10-25'),('mx','tw2','EU milestone','2026-12-01')");
        const string MD = "INSERT INTO MilestoneDependencies(Id,MilestoneId,DependsOnMilestoneId,CreatedByUserId,CreatedAt) VALUES(?,?,?,'rte',?)";
        Check(db, MD, true, "a milestone depends on another of the same release", ["d1", "mb", "ma", Now]);
        Check(db, MD, true, "a milestone depends on a milestone of another release (same workspace)", ["d2", "mc", "mb", Now]);
        Check(db, MD, false, "the same dependency twice", ["d3", "mb", "ma", Now], "UNIQUE");
        Check(db, MD, false, "a milestone that depends on itself", ["d4", "ma", "ma", Now], "cannot depend on itself");
        Check(db, MD, false, "a two-milestone loop (A needs B, B needs A)", ["d5", "ma", "mb", Now], "cannot depend on itself");
        Check(db, MD, false, "a longer loop across releases (A needs C, C needs B, B needs A)", ["d6", "ma", "mc", Now], "cannot depend on itself");
        Check(db, MD, true, "a diamond is not a loop (D needs A)", ["d7", "md", "ma", Now]);
        Check(db, MD, true, "... and C needs D", ["d8", "mc", "md", Now]);
        Check(db, MD, false, "a dependency on a milestone of another workspace", ["d9", "ma", "mx", Now], "another workspace");
        Check(db, MD, false, "a dependency from a milestone of another workspace", ["d10", "mx", "ma", Now], "another workspace");
        Check(db, "UPDATE MilestoneDependencies SET DependsOnMilestoneId='md' WHERE Id='d1'", false, "a dependency pointed at another milestone", null, "keeps its two milestones");
        Check(db, "UPDATE MilestoneDependencies SET MilestoneId='md' WHERE Id='d1'", false, "a dependency moved to another milestone", null, "keeps its two milestones");
        Check(db, "DELETE FROM MilestoneDependencies WHERE Id='d8'", true, "a dependency is removed");
        Check(db, MD, true, "after removing C needs D, D may need C", ["d12", "md", "mc", Now]);
        Check(db, "DELETE FROM TrainMilestones WHERE Id='mb'", true, "a milestone is deleted");
        AssertTrue(Count(db, "SELECT COUNT(*) FROM MilestoneDependencies WHERE MilestoneId='mb' OR DependsOnMilestoneId='mb'") == 0, "its dependencies went with it");
    }
    // <<< UPGRADE 024 <<<
    // >>> UPGRADE 025 (REOS-217, D61): scheduled reports, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Scheduled_reports_schedules_recipients_and_the_send_log_with_the_rules_that_keep_them_off_until_asked()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", Now);
        Exec(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('w2','rte','RTE',?)", Now);
        const string SR = "INSERT INTO ScheduledReports(Id,WorkspaceId,Name,ReportKey,Section,Format,FiltersJson,Frequency,WeekDay,DayOfMonth,RunOn,SendTime,ZoneId,Subject,OwnerUserId,Status,ActivatedAt,PausedAt,PauseReason,CompletedAt,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Sr(string id, string name = "Weekly gates", string ws = "default", string? section = null, string fmt = "Html", string freq = "Weekly", int? wd = 1, int? dom = null, string? runOn = null, string owner = "rte", string status = "Draft", string? act = null) =>
            [id, ws, name, "gates", section, fmt, "{}", freq, wd, dom, runOn, "08:00", "America/Chicago", "Gate status", owner, status, act, null, null, null, "rte", Now];
        Check(db, SR, true, "a schedule is made as a draft (off)", Sr("sc1"));
        Check(db, SR, false, "the same name twice in one workspace (any case)", Sr("sc2", name: "WEEKLY GATES"), "UNIQUE");
        Check(db, SR, true, "the same name in another workspace", Sr("sc2", ws: "w2"));
        Check(db, SR, false, "a weekly schedule without a day", Sr("sc3", name: "a", wd: null), "CHECK");
        Check(db, SR, false, "a day of the month above 28", Sr("sc3", name: "a", freq: "Monthly", wd: null, dom: 29), "CHECK");
        Check(db, SR, true, "a monthly schedule", Sr("sc3", name: "Monthly gates", freq: "Monthly", wd: null, dom: 28));
        Check(db, SR, false, "a one-off day that is not a date", Sr("sc4", name: "b", freq: "Once", wd: null, runOn: "tomorrow"), "CHECK");
        Check(db, SR, false, "a section on an HTML schedule", Sr("sc5", name: "c", section: "gates"), "CHECK");
        Check(db, SR, false, "an owner who is not a member of the workspace", Sr("sc6", name: "d", ws: "w2", owner: "rm"), "not a member of this workspace");
        Check(db, SR, false, "switched on at creation with nobody to send to", Sr("sc6", name: "d", status: "Active", act: Now), "at least one recipient");
        Check(db, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=? WHERE Id='sc1'", false, "switched on with nobody to send to", [Now], "at least one recipient");
        const string RR = "INSERT INTO ScheduledReportRecipients(Id,WorkspaceId,ScheduleId,UserId,Address,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?)";
        Check(db, RR, true, "an outside address is added", ["rc1", "default", "sc1", null, "board@example.com", "rte", Now]);
        Check(db, RR, false, "the same address twice on one schedule (any case)", ["rc2", "default", "sc1", null, "BOARD@example.com", "rte", Now], "UNIQUE");
        Check(db, RR, false, "a recipient with both a person and an address", ["rc2", "default", "sc1", "rm", "x@example.com", "rte", Now], "CHECK");
        Check(db, RR, false, "a recipient of a schedule of another workspace", ["rc2", "w2", "sc1", "rte", null, "rte", Now], "same workspace");
        Check(db, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=? WHERE Id='sc1'", true, "switched on once there is a recipient", [Now]);
        Check(db, "DELETE FROM ScheduledReportRecipients WHERE Id='rc1'", false, "the last recipient of a schedule that is on is removed", expect: "last recipient");
        Check(db, "UPDATE ScheduledReportRecipients SET Address='other@example.com' WHERE Id='rc1'", false, "a recipient's address changed", expect: "keeps their schedule, person or address");
        Check(db, "UPDATE ScheduledReports SET ReportKey='portfolio' WHERE Id='sc1'", false, "a schedule's report changed", expect: "keeps its report");
        Check(db, "UPDATE ScheduledReports SET WorkspaceId='w2' WHERE Id='sc1'", false, "a schedule moved to another workspace", expect: "cannot move to another workspace");
        Check(db, "UPDATE ScheduledReports SET Status='Paused', ActivatedAt=NULL, PausedAt=?, PauseReason='The owner left the workspace' WHERE Id='sc1'", true, "a schedule is paused with its reason", [Now]);
        Check(db, "UPDATE ScheduledReports SET Status='Active', ActivatedAt=?, PausedAt=NULL, PauseReason=NULL WHERE Id='sc1'", true, "and resumed", [Now]);
        Check(db, "UPDATE ScheduledReports SET Status='Completed', ActivatedAt=NULL, CompletedAt=? WHERE Id='sc1'", true, "a schedule is completed", [Now]);
        Check(db, "UPDATE ScheduledReports SET Status='Paused', CompletedAt=NULL, PausedAt=?, PauseReason='again' WHERE Id='sc1'", false, "a completed schedule changing state", [Now], "does not change state again");
        var hash = new string('c', 64);
        const string RS = "INSERT INTO ScheduledReportSends(Id,WorkspaceId,ScheduleId,PeriodKey,Kind,Status,OwnerUserId,ReportKey,Format,FiltersJson,CreatedAt,NextAttemptAt,FinishedAt,BodyHash,BodyText,BodyHtml,Subject,RecipientCount,RowCount,AttachmentName,AttachmentType,AttachmentBase64,AttachmentSha256,AttachmentSize) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Pend(string id, string key, string kind = "Schedule", string sched = "sc3", string ws = "default") => [id, ws, sched, key, kind, "Pending", "rte", "gates", "Html", "{}", Now, Now, null, null, null, null, null, null, null, null, null, null, null, null];
        Check(db, RS, true, "a scheduled send claimed (Pending, with a lease time)", Pend("x1", "schedule:2026-12-28T14:00:00Z"));
        Check(db, RS, false, "the same period claimed twice for one schedule (the exactly-once claim)", Pend("x2", "schedule:2026-12-28T14:00:00Z"), "UNIQUE");
        Check(db, RS, false, "a send of a schedule in another workspace", Pend("x4", "manual:x4", "Manual", "sc3", "w2"), "same workspace");
        Check(db, RS, false, "Queued without its stored copy", ["x4", "default", "sc3", "manual:x4", "Manual", "Queued", "rte", "gates", "Html", "{}", Now, null, Now, null, null, null, null, 3, 10, null, null, null, null, null], "CHECK");
        Check(db, RS, false, "an attachment name without its file", ["x4", "default", "sc3", "manual:x4", "Manual", "Queued", "rte", "gates", "Pdf", "{}", Now, null, Now, hash, "t", "h", "s", 3, 10, "gates.pdf", null, null, null, null], "CHECK");
        Check(db, "UPDATE ScheduledReportSends SET PeriodKey='schedule:2026-12-29T14:00:00Z' WHERE Id='x1'", false, "a send's period changed", expect: "keeps its schedule");
        Check(db, "UPDATE ScheduledReportSends SET Status='Queued', NextAttemptAt=NULL, FinishedAt=?, BodyHash=?, BodyText='t', BodyHtml='<p>h</p>', Subject='s', RecipientCount=3, RowCount=12 WHERE Id='x1'", true, "a built report is Queued with its copy", [Now, hash]);
        Check(db, "UPDATE ScheduledReportSends SET BodyHtml='<p>other</p>' WHERE Id='x1'", false, "the stored copy changed", expect: "does not change");
        Check(db, "UPDATE ScheduledReportSends SET Status='Failed' WHERE Id='x1'", false, "a finished send changing state", expect: "does not change state again");
        Check(db, RS, true, "a PDF copy with its attachment", ["x5", "default", "sc3", "manual:x5", "Manual", "Queued", "rte", "gates", "Pdf", "{}", Now, null, Now, hash, "t", "h", "s", 3, 10, "gates.pdf", "application/pdf", "JVBERg==", hash, 5]);
        Check(db, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,EntityType,EntityId,DedupKey,Status,NextAttemptAt,CreatedAt) VALUES('eo1','ceo@example.com','ScheduledReport','S','T','<p>H</p>','ScheduledReportSend','x5','schedrep:x5:rc1','Pending',?,?)", true, "a scheduled report copy in the email outbox (the ScheduledReport category)", [Now, Now]);
        Check(db, "INSERT INTO EmailOutbox(Id,ToAddress,Category,Subject,BodyText,BodyHtml,Status,NextAttemptAt,CreatedAt) VALUES('eo2','ceo@example.com','Weekly','S','T','<p>H</p>','Pending',?,?)", false, "a category outside the list is still refused", [Now, Now], "CHECK");
    }
    // <<< UPGRADE 025 <<<

    // >>> UPGRADE 026 (REOS-169, D61, D64): ServiceNow write-back and CAB approval evidence, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void ServiceNow_writeback_settings_change_requests_and_cab_evidence_with_the_rules_that_keep_it_off_until_asked()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','Payments EU','payments-eu',?)", Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30',?,?,'w2')", Now, Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30',?,?),('t3','R26.12','2026-12-15',?,?)", Now, Now, Now, Now);
        var model = new string('c', 32); var h = new string('a', 64); var h2 = new string('b', 64);
        const string SC = "INSERT INTO ServiceNowChanges(Id,WorkspaceId,ReleaseTrainId,ChangeType,ChangeModel,Operation,ChangeNumber,SysId,CorrelationId,DesiredValue,DesiredHash,AppliedHash,Status,ApprovedByUserId,ApprovedAt,AppliedAt,ClosedAt,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Row(string id, string train = "t1", string typ = "normal", string op = "Create", string? num = null, string? sys = null, string status = "Pending", string? by = null, string? at = null, string? applied = null, string? appliedAt = null, string? closed = null, string value = "{}", string hash = "") =>
            [id, "default", train, typ, model, op, num, sys, $"releaseos:{id}-xxxx", value, hash == "" ? h : hash, applied, status, by, at, appliedAt, closed, Now];

        Check(db, "INSERT INTO ServiceNowWritebackSettings(WorkspaceId) VALUES('default')", true, "a settings row");
        AssertTrue(Rows(db, "SELECT WriteEnabled, RequireApproval, ChangeType, ChangeModel FROM ServiceNowWritebackSettings").Single().SequenceEqual(new object?[] { 0L, 1L, null, null }), "the defaults: off, approval required, no change type, no change model");
        Check(db, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1 WHERE WorkspaceId='default'", false, "write-back on without who and when", expect: "CHECK");
        Check(db, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", false, "write-back on without an explicit change type and model", [Now], "CHECK");
        Check(db, "UPDATE ServiceNowWritebackSettings SET ChangeType='major' WHERE WorkspaceId='default'", false, "a change type outside the three", expect: "CHECK");
        Check(db, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', ChangeType='standard', ChangeModel=? WHERE WorkspaceId='default'", false, "standard changes need the template", [Now, model], "CHECK");
        Check(db, "UPDATE ServiceNowWritebackSettings SET WorkspaceId='w2' WHERE WorkspaceId='default'", false, "settings moved to another workspace", expect: "cannot move to another workspace");
        Check(db, SC, true, "a Create queued Pending", Row("s1"));
        Check(db, SC, false, "a second change request for one release", Row("s2"), "UNIQUE");
        Check(db, SC, false, "an Update for a change request that does not exist yet", Row("s3", train: "t2", op: "Update"), "CHECK");
        Check(db, SC, false, "a number without a sys_id", Row("s3", train: "t2", num: "CHG0030001"), "CHECK");
        Check(db, SC, false, "a standard change without its template", Row("s3", train: "t2", typ: "standard"), "CHECK");
        Check(db, SC, false, "a desired value that is not JSON", Row("s3", train: "t2", value: "{nope"), "CHECK");
        Check(db, SC, false, "Pending but already approved", Row("s3", train: "t2", by: "rte", at: Now), "CHECK");
        Check(db, SC, false, "Applied without a change number", Row("s3", train: "t2", status: "Applied", by: "rte", at: Now, applied: h, appliedAt: Now), "CHECK");
        Check(db, SC, false, "a change request for a release of another workspace", Row("s3", train: "tw2"), "belongs to another workspace");
        Check(db, "UPDATE ServiceNowChanges SET ReleaseTrainId='t2' WHERE Id='s1'", false, "a change request moved to another release", expect: "keeps its release, its number and its sys_id");
        Check(db, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='s1'", true, "a person approves the Create", [Now]);
        Check(db, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ChangeNumber='CHG0030001', SysId=? WHERE Id='s1'", false, "applied while write-back is OFF", [Now, model], "switched off");
        Exec(db, "UPDATE ServiceNowWritebackSettings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', ChangeType='normal', ChangeModel=? WHERE WorkspaceId='default'", Now, model);
        Check(db, SC, true, "a second release's Create queued Pending", Row("s4", train: "t2"));
        Check(db, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='s4'", false, "applied without ever being approved", [Now], "only after it was approved");
        Check(db, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ChangeNumber='CHG0030001', SysId=? WHERE Id='s1'", true, "an approved Create applied once write-back is ON", [Now, model]);
        Check(db, "UPDATE ServiceNowChanges SET ChangeNumber='CHG0030002' WHERE Id='s1'", false, "the change number rewritten", expect: "keeps its release, its number and its sys_id");
        Check(db, "UPDATE ServiceNowChanges SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"a\":1}' WHERE Id='s1'", true, "a later desired value is queued as an Update, Pending again", [h2]);
        Check(db, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='s1'", false, "approved with no person while approval is required", [Now], "requires a person to approve");
        Check(db, SC, false, "queued Approved without a person while approval is required", Row("s5", train: "t3", status: "Approved", at: Now), "requires a person to approve");
        Exec(db, "UPDATE ServiceNowWritebackSettings SET RequireApproval=0 WHERE WorkspaceId='default'");
        Check(db, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='s1'", true, "approved with no person once approval is switched off", [Now]);
        Check(db, "UPDATE ServiceNowChanges SET Operation='Close', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"state\":\"3\"}' WHERE Id='s1'", true, "the release completes: a Close is queued", [new string('e', 64)]);
        Check(db, "UPDATE ServiceNowChanges SET Status='Approved', ApprovedAt=?, ApprovedByUserId='rte' WHERE Id='s1'", true, "a person approves the Close", [Now]);
        Check(db, "UPDATE ServiceNowChanges SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ClosedAt=? WHERE Id='s1'", true, "the Close is applied", [Now, Now]);
        Check(db, "UPDATE ServiceNowChanges SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL WHERE Id='s1'", false, "a closed change request written again", expect: "closed ServiceNow change request is not written again");

        const string CO = "INSERT INTO ServiceNowCabObservations(Id,WorkspaceId,ReleaseTrainId,StageGateId,ChangeNumber,Approval,RawApproval,ChangeState,EvidenceHash,ObservedAt) VALUES(?,?,?,?,?,?,?,?,?,?)";
        Check(db, CO, true, "a CAB approval observed against the release", ["o1", "default", "t1", null, "CHG0030001", "Approved", "approved", "Scheduled", h, Now]);
        Check(db, CO, true, "a CAB approval observed against a gate of that release", ["o2", "default", "t1", "g1", "CHG0030001", "Requested", "requested", "Authorize", h2, Now]);
        Check(db, CO, false, "an approval outside the four", ["o3", "default", "t1", null, "CHG0030001", "Maybe", "maybe", null, h, Now], "CHECK");
        Check(db, CO, false, "an observation for a release of another workspace", ["o3", "default", "tw2", null, "CHG0030001", "Approved", "approved", null, h, Now], "belongs to another workspace");
        Check(db, CO, false, "an observation against a gate of another release", ["o3", "default", "t2", "g1", "CHG0030001", "Approved", "approved", null, h, Now], "gate belongs to another release");
        Check(db, "UPDATE ServiceNowCabObservations SET Approval='Rejected' WHERE Id='o1'", false, "an observation edited (it is evidence)", expect: "evidence and is never changed");
        AssertTrue(Rows(db, "SELECT Id, Status FROM StageGates WHERE ReleaseTrainId='t1' ORDER BY Id").Select(r => ((string)r[0]!, (string)r[1]!)).SequenceEqual([("g1", "Pending"), ("g2", "InProgress")]), "an Approved CAB observation left every gate as it was (an input, never a certification)");
        Check(db, "DELETE FROM ReleaseTrains WHERE Id='tw2'", true, "deleting a release removes its change request rows");
    }
    // <<< UPGRADE 026 <<<

    // >>> UPGRADE 027 (REOS-170, D61): the read-only GitHub App, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Github_app_installations_repositories_pull_requests_tags_and_the_release_manifest_snapshot()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", Now);
        string Sha1 = new('a', 40), Sha2 = new('b', 40), Sha3 = new('c', 40);
        const string GI = "INSERT INTO GitHubInstallations(Id,WorkspaceId,InstallationId,AppId,AccountLogin,Status,GrantedPermissions,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,'rte',?)";
        const string RO = "{\"metadata\":\"read\",\"pull_requests\":\"read\",\"contents\":\"read\"}";
        const string GR = "INSERT INTO GitHubRepositories(Id,WorkspaceId,InstallationRowId,FullName,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,'rte',?)";
        const string GP = "INSERT INTO GitHubPullRequests(Id,WorkspaceId,RepositoryId,Number,Title,AuthorLogin,BaseRef,MergedAt,MergeCommitSha,Source,FirstSeenAt,LastSeenAt) VALUES(?,?,?,?,?,'dev1','main',?,?,?,?,?)";
        const string GT = "INSERT INTO GitHubTags(Id,WorkspaceId,RepositoryId,Name,CommitSha,CommitAt,FirstSeenAt,LastSeenAt) VALUES(?,?,?,?,?,?,?,?)";
        const string GM = "INSERT INTO GitHubManifests(Id,WorkspaceId,ReleaseTrainId,RepositoryId,FromTag,ToTag,FromSha,ToSha,CommitCount,PullRequestCount,BuiltByUserId,BuiltAt) VALUES(?,?,?,?,?,?,?,?,?,?,'rte',?)";
        const string GMI = "INSERT INTO GitHubManifestItems(Id,ManifestId,WorkspaceId,Number,Title,AuthorLogin,MergedAt,MergeCommitSha) VALUES(?,?,?,?,?,'dev1',?,?)";
        Check(db, GI, true, "a read-only installation", ["gi1", "default", 1001, 55, "acme", "Active", RO, Now]);
        Check(db, GI, true, "the same installation id in another workspace", ["gi2", "w2", 1001, 55, "acme", "Active", RO, Now]);
        Check(db, GI, false, "the same installation id twice in a workspace", ["gi3", "default", 1001, 55, "acme", "Active", RO, Now], "UNIQUE");
        Check(db, GI, false, "an installation with a write permission", ["gi3", "default", 1002, 55, "acme", "Active", "{\"contents\":\"write\"}", Now], "read-only");
        Check(db, GI, false, "an installation with an admin permission", ["gi3", "default", 1002, 55, "acme", "Active", "{\"organization_administration\":\"admin\"}", Now], "read-only");
        Check(db, GI, false, "permissions that are not a JSON object", ["gi3", "default", 1002, 55, "acme", "Active", "[1]", Now], "CHECK");
        Check(db, GI, false, "a status outside Active/Suspended/Removed", ["gi3", "default", 1002, 55, "acme", "Gone", RO, Now], "CHECK");
        Check(db, GI, false, "an account login with a space", ["gi3", "default", 1002, 55, "ac me", "Active", RO, Now], "CHECK");
        Check(db, @"UPDATE GitHubInstallations SET GrantedPermissions='{""pull_requests"":""write""}' WHERE Id='gi1'", false, "an installation widened to write later", null, expect: "read-only");
        Check(db, @"UPDATE GitHubInstallations SET GrantedPermissions='{""pull_requests"":""read""}', Version=2 WHERE Id='gi1'", true, "an installation narrowed to read");
        Check(db, @"UPDATE GitHubInstallations SET WorkspaceId='w2' WHERE Id='gi1'", false, "an installation moved to another workspace", null, expect: "cannot move to another workspace");
        Check(db, GR, true, "a repository", ["gr1", "default", "gi1", "acme/shop", Now]);
        Check(db, GR, false, "the same repository twice in a workspace", ["gr2", "default", "gi1", "acme/shop", Now], "UNIQUE");
        Check(db, GR, false, "a repository name with upper case", ["gr2", "default", "gi1", "Acme/Shop", Now], "CHECK");
        Check(db, GR, false, "a repository name without an owner", ["gr2", "default", "gi1", "shop", Now], "CHECK");
        Check(db, GR, false, "a repository name with three parts", ["gr2", "default", "gi1", "a/b/c", Now], "CHECK");
        Check(db, GR, false, "a repository of an installation in another workspace", ["gr2", "w2", "gi1", "acme/other", Now], "belongs to another workspace");
        Check(db, @"UPDATE GitHubRepositories SET InstallationRowId='gi2' WHERE Id='gr1'", false, "a repository moved to another installation", null, expect: "cannot move to another workspace");
        Check(db, GP, true, "a merged pull request", ["pr1", "default", "gr1", 11, "Add cart", Now, Sha1, "Webhook", Now, Now]);
        Check(db, GP, false, "the same pull request number twice (a replay is an upsert)", ["pr2", "default", "gr1", 11, "Add cart", Now, Sha1, "Sync", Now, Now], "UNIQUE");
        Check(db, GP, false, "a merge commit that is not a hash", ["pr2", "default", "gr1", 12, "Fix", Now, "XYZ", "Sync", Now, Now], "CHECK");
        Check(db, GP, false, "a number of zero", ["pr2", "default", "gr1", 0, "Fix", Now, Sha2, "Sync", Now, Now], "CHECK");
        Check(db, GP, false, "an empty title", ["pr2", "default", "gr1", 12, "", Now, Sha2, "Sync", Now, Now], "CHECK");
        Check(db, GP, false, "a source outside Webhook/Sync", ["pr2", "default", "gr1", 12, "Fix", Now, Sha2, "Manual", Now, Now], "CHECK");
        Check(db, GP, false, "a pull request of a repository in another workspace", ["pr2", "w2", "gr1", 12, "Fix", Now, Sha2, "Sync", Now, Now], "belongs to another workspace");
        Check(db, @"UPDATE GitHubPullRequests SET Number=99 WHERE Id='pr1'", false, "a merged pull request renumbered", null, expect: "does not change");
        Check(db, @"UPDATE GitHubPullRequests SET MergeCommitSha=? WHERE Id='pr1'", false, "a merge commit rewritten", [Sha2], "does not change");
        Check(db, @"UPDATE GitHubPullRequests SET Title='Add shopping cart', LastSeenAt=? WHERE Id='pr1'", true, "a title edited on GitHub is followed", [Now]);
        Check(db, GT, true, "a tag", ["tg1", "default", "gr1", "v1.0.0", Sha1, Now, Now, Now]);
        Check(db, GT, false, "the same tag twice", ["tg2", "default", "gr1", "v1.0.0", Sha2, Now, Now, Now], "UNIQUE");
        Check(db, GT, false, "a tag name with a space", ["tg2", "default", "gr1", "v 1", Sha2, Now, Now, Now], "CHECK");
        Check(db, GT, false, "a tag of a repository in another workspace", ["tg2", "w2", "gr1", "v2.0.0", Sha2, Now, Now, Now], "belongs to another workspace");
        Check(db, GT, true, "a second tag", ["tg3", "default", "gr1", "v1.1.0", Sha3, Now, Now, Now]);
        Check(db, @"UPDATE GitHubTags SET ReleaseName='Shop 1.1', ReleasePublishedAt=? WHERE Id='tg3'", true, "a release published on a tag", [Now]);
        Check(db, GM, true, "a manifest between two tags, linked to a release", ["gm1", "default", "t1", "gr1", "v1.0.0", "v1.1.0", Sha1, Sha3, 4, 1, Now]);
        Check(db, GM, true, "a rebuild is a new manifest", ["gm2", "default", "t1", "gr1", "v1.0.0", "v1.1.0", Sha1, Sha3, 4, 1, Now]);
        Check(db, GM, false, "a manifest from a tag to itself", ["gm3", "default", "t1", "gr1", "v1.0.0", "v1.0.0", Sha1, Sha1, 0, 0, Now], "CHECK");
        Check(db, GM, false, "a manifest of a repository in another workspace", ["gm3", "w2", "t1", "gr1", "v1.0.0", "v1.1.0", Sha1, Sha3, 0, 0, Now], "belongs to another workspace");
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('t-eu','EU1','2026-10-30',?,?,'w2')", Now, Now);
        Check(db, GM, false, "a manifest linked to a release in another workspace", ["gm3", "default", "t-eu", "gr1", "v1.0.0", "v1.1.0", Sha1, Sha3, 0, 0, Now], "belongs to another workspace");
        Check(db, @"UPDATE GitHubManifests SET PullRequestCount=9 WHERE Id='gm1'", false, "a manifest edited", null, expect: "snapshot");
        Check(db, @"DELETE FROM GitHubManifests WHERE Id='gm2'", false, "a manifest deleted", null, expect: "never deleted");
        Check(db, GMI, true, "a pull request in a manifest", ["mi1", "gm1", "default", 11, "Add cart", Now, Sha2]);
        Check(db, GMI, false, "the same pull request twice in a manifest", ["mi2", "gm1", "default", 11, "Add cart", Now, Sha2], "UNIQUE");
        Check(db, GMI, false, "an item of a manifest in another workspace", ["mi2", "gm1", "w2", 12, "x", Now, Sha2], "belongs to another workspace");
        Check(db, @"UPDATE GitHubManifestItems SET Title='Other' WHERE Id='mi1'", false, "a manifest item edited", null, expect: "snapshot");
        Check(db, @"DELETE FROM GitHubManifestItems WHERE Id='mi1'", false, "a manifest item deleted", null, expect: "never deleted");
        Check(db, @"UPDATE GitHubManifestItems SET ManifestId='gm2' WHERE Id='mi1'", false, "a manifest item moved to another manifest", null, expect: "snapshot");
    }
    // <<< UPGRADE 027 <<<

    // >>> UPGRADE 028 (REOS-199, D45): the tenant above workspaces, ported from tests/reference/test_schema.py. The database here is the one the EF migrations build. >>>
    [Fact]
    public void Tenants_a_tenant_never_crosses()
    {
        const string TnInsert = "must belong to the tenant of its workspace";
        const string TnMove = "cannot move to another tenant";
        using var db = fx.Fresh();
        Check(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", true, "a second tenant", [Now]);
        Check(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','Acme again','acme',?)", false, "a tenant slug twice", [Now], "UNIQUE");
        Check(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','X','not a slug',?)", false, "a tenant slug with spaces", [Now], "CHECK");
        Check(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('t3','  ','t3',?)", false, "a blank tenant name", [Now], "CHECK");
        Check(db, "INSERT INTO Tenants(Id,Name,Slug,Status,CreatedAt) VALUES('t3','X','t3','Gone',?)", false, "a tenant status outside Active and Suspended", [Now], "CHECK");
        AssertTrue(Rows(db, "SELECT Id, Name, Slug, Status FROM Tenants WHERE Id='default'").Single().SequenceEqual(["default", "Default", "default", "Active"]), "the default tenant exists in a new database");
        AssertTrue((string)Rows(db, "SELECT TenantId FROM Workspaces WHERE Id='default'").Single()[0]! == "default", "the default workspace is in the default tenant");
        AssertTrue((string)Rows(db, "SELECT TenantId FROM ReleaseTrains WHERE Id='t1'").Single()[0]! == "default", "a root row written without a tenant lands in the default one");
        Check(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", true, "a workspace inside the second tenant", [Now]);
        Check(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wx','X','wx',?,'nobody')", false, "a workspace of a tenant that does not exist", [Now], "FOREIGN KEY");
        Check(db, "UPDATE Workspaces SET TenantId='acme' WHERE Id='default'", false, "a workspace moved to another tenant", null, "A workspace " + TnMove);
        Check(db, "UPDATE Users SET TenantId='acme' WHERE Id='rte'", false, "a person moved to another tenant", null, "A person " + TnMove);
        Check(db, "UPDATE Tenants SET Name='Acme Inc' WHERE Id='acme'", true, "a tenant renamed");
        Check(db, "UPDATE Tenants SET Id='acme2' WHERE Id='acme'", false, "a tenant id changed", null, "never changes");
        Check(db, "DELETE FROM Tenants WHERE Id='default'", false, "the default tenant deleted", null, "default tenant cannot be deleted");
        Check(db, "DELETE FROM Tenants WHERE Id='acme'", false, "a tenant that holds workspaces deleted", null, "FOREIGN KEY");
        Check(db, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('tw','ops','Ops','wt','acme')", true, "a team of the tenant's own workspace, stamped with the tenant");
        Check(db, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tx','ops2','Ops','wt')", false, "a row of Acme's workspace left in the default tenant", null, TnInsert);
        Check(db, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('ty','ops3','Ops','default','acme')", false, "a row of the default workspace stamped with Acme", null, TnInsert);
        Check(db, "INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('tz','ops4','Ops','wt','nobody')", false, "a row stamped with a tenant that does not exist is refused by the tenant rule first", null, TnInsert);
        Check(db, "UPDATE Teams SET TenantId='default' WHERE Id='tw'", false, "a row moved to the default tenant", null, TnMove);
        Check(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wt','rte','RTE',?,'acme')", false, "a person of the default tenant added to Acme's workspace", [Now], "own tenant");
        Check(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('wt','rte','RTE',?)", false, "the same person added with the default tenant", [Now], TnInsert);
        Exec(db, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme')");
        Check(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wt','ua','RTE',?,'acme')", true, "a person of Acme added to Acme's workspace", [Now]);
        Check(db, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('default','ua','RTE',?)", false, "a person of Acme added to a default-tenant workspace", [Now], "own tenant");
        Check(db, "UPDATE WorkspaceMembers SET UserId='ua' WHERE WorkspaceId='default' AND UserId='dev'", false, "a membership handed to a person of another tenant", null, "own tenant");

        // every root table: the insert rule, and (unless an append-only rule already refuses every update) the move rule
        var roots = Rows(db, "SELECT m.name FROM sqlite_master m WHERE m.type='table' AND m.name NOT IN ('Users','Workspaces','Tenants') AND m.name NOT LIKE '__EF%' AND m.name NOT LIKE 'sqlite_%' AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name='TenantId') AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name='WorkspaceId')")   // REOS-200's tables are the tenant's own: TenantId, no WorkspaceId
            .Select(r => (string)r[0]!).Order().ToList();
        string[] appendOnly = ["AiCreditPacks", "GitHubManifestItems", "GitHubManifests", "SecretAccessLog", "ServiceNowCabObservations"];
        AssertTrue(roots.Count == 75, "TenantId on every table that has WorkspaceId (75), on Users and on Workspaces, and on TenantKeys (REOS-202, no workspace)", roots.Count.ToString());
        AssertTrue(Rows(db, "SELECT m.name FROM sqlite_master m WHERE m.type='table' AND m.name NOT LIKE '__EF%' AND m.name NOT LIKE 'sqlite_%' AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name='WorkspaceId') AND NOT EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name='TenantId')").Count == 0,
            "no table with WorkspaceId lacks TenantId");
        var noMoveRule = roots.Where(t => Count(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name=?", $"trg_Tn_{t}_Update") == 0).ToList();
        AssertTrue(noMoveRule.SequenceEqual(appendOnly), "every root table but the five whose own rule refuses every update has the tenant move rule", string.Join(",", noMoveRule));
        foreach (var t in roots)
            Check(db, $"INSERT INTO {t}(WorkspaceId,TenantId) VALUES('wt','default')", false, $"{t}: a row of Acme's workspace stamped with the default tenant", null, TnInsert);

        // the move rule needs a row in each table: a scratch database with every other rule removed, rows filled in by column type
        using var ds = fx.Fresh();
        Exec(ds, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", Now);
        Exec(ds, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", Now);
        foreach (var n in Rows(ds, "SELECT name FROM sqlite_master WHERE type='trigger' AND name NOT LIKE 'trg_Tn_%'").Select(r => (string)r[0]!).ToList())
            Exec(ds, $"DROP TRIGGER {n}");
        Exec(ds, "PRAGMA ignore_check_constraints=ON");
        Exec(ds, "PRAGMA foreign_keys=OFF");
        if (TestProvider.IsPostgres)   // the same three switches on Postgres: no CHECKs (dropped), no foreign-key checks (replica role), the tenant-move triggers still fire (ENABLE ALWAYS); REOS-226
        {
            using var sw = ds.CreateCommand();
            sw.CommandText = @"DO $do$ DECLARE r record; BEGIN
                FOR r IN SELECT conrelid::regclass AS t, conname FROM pg_constraint WHERE contype = 'c' AND connamespace = 'public'::regnamespace LOOP EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', r.t, r.conname); END LOOP;
                FOR r IN SELECT tgrelid::regclass AS t, tgname FROM pg_trigger WHERE NOT tgisinternal AND tgname ~ '^t[0-9]+_trg_Tn_' LOOP EXECUTE format('ALTER TABLE %s ENABLE ALWAYS TRIGGER %I', r.t, r.tgname); END LOOP;
                END $do$; SET session_replication_role = replica;";
            sw.ExecuteNonQuery();
        }
        foreach (var t in roots)
        {
            var cols = Rows(ds, $"SELECT name, type, \"notnull\", dflt_value, pk FROM pragma_table_info('{t}')")
                .Where(c => (string)c[0]! is not ("WorkspaceId" or "TenantId") && Convert.ToInt64(c[2]) == 1 && c[3] is null && !(Convert.ToInt64(c[4]) > 0 && ((string)c[1]!).ToUpperInvariant() == "INTEGER")).ToList();
            var names = string.Join(",", new[] { "WorkspaceId", "TenantId" }.Concat(cols.Select(c => (string)c[0]!)));
            var vals = string.Join(",", new[] { "'wt'", "'acme'" }.Concat(cols.Select(c => ((string)c[1]!).ToUpperInvariant() is "INTEGER" or "REAL" ? "0" : "'x'")));
            Exec(ds, $"INSERT INTO {t}({names}) VALUES({vals})");
        }
        foreach (var t in roots.Where(t => !appendOnly.Contains(t)))
        {
            Check(ds, $"UPDATE {t} SET TenantId='default' WHERE WorkspaceId='wt'", false, $"{t}: a row moved to another tenant", null, TnMove);
            Check(ds, $"UPDATE {t} SET TenantId='acme' WHERE WorkspaceId='wt'", true, $"{t}: a write that leaves the tenant alone");
        }
    }
    // <<< UPGRADE 028 <<<

    // >>> UPGRADE 029 (REOS-200): per-tenant SSO and SCIM, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Sso_and_scim_tables_never_cross_tenants()
    {
        const string TnMove = "cannot move to another tenant";
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Now, Now);
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod',?,'acme'),('wg','Globex prod','globex-prod',?,'globex')", Now, Now);
        Exec(db, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme admin','RTE','acme'),('ub','b@acme.example','Acme two','Viewer','acme'),('ug','g@globex.example','Globex admin','RTE','globex')");
        const string Idp = "INSERT INTO TenantIdentityProviders(Id,Protocol,Status,DisplayName,Issuer,ClientId,SsoUrl,CreatedByUserId,CreatedAt,TenantId,DefaultWorkspaceId) VALUES(?,?,?,?,?,?,?,'ua',?,?,?)";
        Check(db, Idp, true, "an OIDC connection for Acme, still a draft", ["i1", "Oidc", "Draft", "Acme Entra", "https://login.example/acme/v2.0", "client-1", null, Now, "acme", "wa"]);
        Check(db, Idp, false, "a second connection for the same tenant", ["i2", "Oidc", "Draft", "Again", "https://login.example/acme2", "c", null, Now, "acme", null], "UNIQUE");
        Check(db, Idp, false, "another tenant's connection with an issuer already taken", ["i3", "Oidc", "Draft", "Steal", "https://login.example/acme/v2.0", "c", null, Now, "globex", null], "UNIQUE");
        Check(db, Idp, false, "a connection naming a workspace of another tenant to join", ["i3", "Oidc", "Draft", "Globex", "https://login.example/globex", "c", null, Now, "globex", "wa"], "must be a workspace of the tenant");
        Check(db, Idp, false, "a SAML connection created active, with no certificate yet", ["i3", "Saml", "Active", "Globex", "https://idp.example/globex", null, "https://idp.example/sso", Now, "globex", null], "without a trusted signing certificate");
        Check(db, Idp, true, "a SAML connection for Globex, a draft", ["i3", "Saml", "Draft", "Globex SAML", "https://idp.example/globex", null, "https://idp.example/sso", Now, "globex", "wg"]);
        Check(db, "UPDATE TenantIdentityProviders SET DefaultWorkspaceId='wg' WHERE Id='i1'", false, "a connection pointed at another tenant's workspace", null, "must be a workspace of the tenant");
        Check(db, "UPDATE TenantIdentityProviders SET Status='Active' WHERE Id='i3'", false, "a SAML connection turned on with no trusted certificate", null, "without a trusted signing certificate");
        Check(db, "UPDATE TenantIdentityProviders SET EnforceSso=1 WHERE Id='i1'", false, "SSO enforced on a connection that is not active", null, "CHECK");
        Check(db, "UPDATE TenantIdentityProviders SET Status='Active', EnforceSso=1 WHERE Id='i1'", true, "an OIDC connection turned on and enforced");
        Check(db, "UPDATE TenantIdentityProviders SET TenantId='globex' WHERE Id='i1'", false, "a connection moved to another tenant", null, TnMove);
        var pem = "-----BEGIN CERTIFICATE-----" + new string('A', 120) + "-----END CERTIFICATE-----";
        const string Cert = "INSERT INTO TenantIdpCertificates(Id,ProviderId,ThumbprintSha256,CertificatePem,NotBeforeAt,NotAfterAt,AddedByUserId,AddedAt,TenantId) VALUES(?,?,?,?,?,?,'ug',?,?)";
        Check(db, Cert, false, "a certificate added to another tenant's connection", ["c1", "i3", new string('a', 64), pem, "2026-01-01T00:00:00Z", "2028-01-01T00:00:00Z", Now, "acme"], "tenant of its identity provider");
        Check(db, Cert, true, "a signing certificate for Globex's connection", ["c1", "i3", new string('a', 64), pem, "2026-01-01T00:00:00Z", "2028-01-01T00:00:00Z", Now, "globex"]);
        Check(db, "UPDATE TenantIdentityProviders SET Status='Active' WHERE Id='i3'", true, "a SAML connection turned on once it has a trusted certificate");
        Check(db, "UPDATE TenantIdpCertificates SET Status='Retired', RetiredAt=?, RetiredByUserId='ug' WHERE Id='c1'", false, "the last trusted certificate of an active SAML connection retired", [Now], "add the new one first");
        Check(db, Cert, true, "the new certificate added beside the old one (rotation)", ["c2", "i3", new string('b', 64), pem, "2026-06-01T00:00:00Z", "2029-01-01T00:00:00Z", Now, "globex"]);
        Check(db, "UPDATE TenantIdpCertificates SET Status='Retired', RetiredAt=?, RetiredByUserId='ug' WHERE Id='c1'", true, "the old certificate retired once another is trusted", [Now]);
        Check(db, "UPDATE TenantIdpCertificates SET TenantId='acme' WHERE Id='c2'", false, "a certificate moved to another tenant", null, TnMove);
        const string Map = "INSERT INTO TenantGroupRoleMappings(Id,ExternalGroup,Role,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,'ua',?,?)";
        Check(db, Map, true, "a group mapped to a role", ["m1", "release-managers", "ReleaseManager", Now, "acme"]);
        Check(db, Map, false, "the same group mapped twice in a tenant", ["m2", "release-managers", "RTE", Now, "acme"], "UNIQUE");
        Check(db, Map, true, "the same group name in another tenant", ["m3", "release-managers", "Viewer", Now, "globex"]);
        Check(db, Map, false, "a group mapped to a role that does not exist", ["m4", "x", "Admin", Now, "acme"], "CHECK");
        Check(db, "UPDATE TenantGroupRoleMappings SET TenantId='globex' WHERE Id='m1'", false, "a mapping moved to another tenant", null, TnMove);
        const string Tok = "INSERT INTO ScimTokens(Id,Name,TokenPrefix,TokenSha256,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,?,'ua',?,?)";
        Check(db, Tok, true, "a SCIM token (only its SHA-256)", ["t1", "Entra", "scim_ab", new string('a', 64), Now, "acme"]);
        Check(db, Tok, false, "a token hash that is not a SHA-256", ["t2", "x", "scim_ab", "secret-token-in-clear", Now, "acme"], "CHECK");
        Check(db, "UPDATE ScimTokens SET TenantId='globex' WHERE Id='t1'", false, "a SCIM token moved to another tenant", null, TnMove);
        const string Su = "INSERT INTO ScimUsers(UserId,UserName,ExternalId,ProvisionedAt,LastSyncedAt,TenantId) VALUES(?,?,?,?,?,?)";
        Check(db, Su, true, "a provisioned person of Acme", ["ua", "a@acme.example", "ext-1", Now, Now, "acme"]);
        Check(db, Su, false, "a person of Acme provisioned into Globex", ["ub", "b@acme.example", "ext-2", Now, Now, "globex"], "tenant of the provisioning");
        Check(db, Su, false, "the same user name twice in a tenant", ["ub", "A@ACME.EXAMPLE", "ext-2", Now, Now, "acme"], "UNIQUE");
        Check(db, "UPDATE ScimUsers SET TenantId='globex' WHERE UserId='ua'", false, "a provisioned person moved to another tenant", null, TnMove);
        const string Sg = "INSERT INTO ScimGroups(Id,DisplayName,ExternalId,CreatedAt,LastChangedAt,TenantId) VALUES(?,?,?,?,?,?)";
        Check(db, Sg, true, "a group pushed by Acme's identity provider", ["g1", "release-managers", "gx-1", Now, Now, "acme"]);
        Check(db, Sg, true, "the same group name in another tenant", ["g3", "release-managers", "gx-1", Now, Now, "globex"]);
        const string Sm = "INSERT INTO ScimGroupMembers(GroupId,UserId,AddedAt,TenantId) VALUES(?,?,?,?)";
        Check(db, Sm, true, "a person added to a group of the same tenant", ["g1", "ua", Now, "acme"]);
        Check(db, Sm, false, "a person of another tenant added to Acme's group", ["g1", "ug", Now, "acme"], "one tenant");
        Check(db, Sm, false, "a person added to another tenant's group", ["g3", "ua", Now, "globex"], "one tenant");
        Check(db, "UPDATE ScimGroups SET TenantId='globex' WHERE Id='g1'", false, "a group moved to another tenant", null, TnMove);
        Check(db, "UPDATE ScimGroupMembers SET TenantId='globex' WHERE GroupId='g1'", false, "a membership moved to another tenant", null, TnMove);
        const string Rp = "INSERT INTO SsoAssertionReplays(TenantId,AssertionId,SeenAt,ExpiresAt) VALUES(?,?,?,'2099-01-01T00:00:00Z')";
        Check(db, Rp, true, "a SAML assertion id recorded", ["acme", "_abc123", Now]);
        Check(db, Rp, false, "the same assertion id replayed to the same tenant", ["acme", "_abc123", Now], "UNIQUE");
        Check(db, "UPDATE Users SET IdpIssuer='https://login.example/acme/v2.0', IdpSubject='sub-1' WHERE Id='ug'", false, "Acme's identity bound to a Globex account", null, "cannot be bound to an account of another tenant");
        Check(db, "UPDATE Users SET IdpIssuer='https://login.example/acme/v2.0', IdpSubject='sub-1' WHERE Id='ua'", true, "Acme's identity bound to an Acme account");
        Check(db, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId,IdpIssuer,IdpSubject) VALUES('uz','z@globex.example','Z','Viewer','globex','https://login.example/acme/v2.0','sub-9')", false, "a Globex account created already bound to Acme's identity", null, "cannot be bound to an account of another tenant");
    }
    // <<< UPGRADE 029 <<<

    // >>> UPGRADE 030 (REOS-202): per-tenant secrets, ported from tests/reference/test_schema.py. The database here is the one the EF migrations build. >>>
    [Fact]
    public void Tenant_keys_hold_only_wrapped_keys_and_the_secret_access_log_is_append_only()
    {
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", Now);
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('beta','Beta','beta',?)", Now);
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wt','Acme prod','acme-prod',?,'acme')", Now);
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", true, "a first active data key for a tenant", ["k1", "acme", 1, "Local", "ReleaseMgmt.TenantKek.v1:acme:1", 1, "d3JhcHBlZC1rZXk=", "Active", Now, "rte"]);
        Exec(db, "SELECT TenantId, KeyVersion, Status, KekVersion, Version FROM TenantKeys WHERE Id='k1'");
        AssertTrue(string.Join("|", Rows(db, "SELECT TenantId, KeyVersion, Status, KekVersion, Version FROM TenantKeys WHERE Id='k1'").Single()) == "acme|1|Active|1|1", "a key row starts at KeyVersion 1 and Version 1 with its wrapped key");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a second active key for the same tenant", ["k2", "acme", 2, "Local", "ref", 1, "d3JhcHBlZA==", "Active", Now, "rte"], "UNIQUE");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "the same key version twice for a tenant", ["k2", "acme", 1, "Local", "ref", 1, "d3JhcHBlZA==", "Retired", Now, "rte"], "UNIQUE");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", true, "an active key of another tenant (one active key per tenant, not per host)", ["kb", "beta", 1, "Aws", "arn:aws:kms:eu-west-1:111122223333:key/abc", 1, "d3JhcHBlZA==", "Active", Now, null]);
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", true, "a retired key of the same tenant beside the active one", ["k0", "acme", 3, "Local", "ref", 1, "d3JhcHBlZA==", "Retired", Now, "rte"]);
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a key version below 1", ["kx", "acme", 0, "Local", "ref", 1, "d3JhcHBlZA==", "Retired", Now, "rte"], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a provider outside Local, Aws, Azure and Gcp", ["kx", "acme", 9, "Oracle", "ref", 1, "d3JhcHBlZA==", "Retired", Now, "rte"], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a KEK version below 1", ["kx", "acme", 9, "Local", "ref", 0, "d3JhcHBlZA==", "Retired", Now, "rte"], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a key status outside Active, Retired and Destroyed", ["kx", "acme", 9, "Local", "ref", 1, "d3JhcHBlZA==", "Gone", Now, "rte"], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a key with no KMS reference", ["kx", "acme", 9, "Local", "", 1, "d3JhcHBlZA==", "Retired", Now, "rte"], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a key row for a creator who does not exist", ["kx", "acme", 9, "Local", "ref", 1, "d3JhcHBlZA==", "Retired", Now, "nobody"], "FOREIGN KEY");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "an active key with no wrapped data key", ["kx", "acme", 9, "Local", "ref", 1, "", "Active", Now, "rte"], "needs a wrapped data key");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", false, "a key for a tenant that does not exist is refused by the tenant rule before the foreign key", ["kx", "nobody", 1, "Local", "ref", 1, "d3JhcHBlZA==", "Active", Now, "rte"], "must belong to an existing tenant");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt) VALUES('kx','acme',9,'Local','ref','d3JhcHBlZA==','Destroyed',?)", false, "a destroyed key that still holds a wrapped key and has no destruction time", [Now], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('kx','acme',9,'Local','ref','','Destroyed',?,?)", true, "a destroyed key has an empty wrapped key and a destruction time", [Now, Now]);
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','','Destroyed',?,NULL)", false, "a destroyed key with no destruction time", [Now], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','d3JhcHBlZA==','Retired',?,?)", false, "a key that is not destroyed but has a destruction time", [Now, Now], "CHECK");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyedAt) VALUES('ky','acme',10,'Local','ref','','Destroyed',?,?)", true, "a second destroyed key (destroyed keys are not unique)", [Now, Now]);
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,WrappedDataKey,Status,CreatedAt,DestroyReason) VALUES('kz','acme',11,'Local','ref','d3JhcHBlZA==','Retired',?,'')", false, "a blank destroy reason", [Now], "CHECK");
        Check(db, "UPDATE TenantKeys SET WrappedDataKey='' WHERE Id='k1'", false, "an active key emptied of its wrapped key", null, "needs a wrapped data key");
        Check(db, "UPDATE TenantKeys SET Status='Active', WrappedDataKey='' WHERE Id='k0'", false, "a retired key made active with no wrapped key", null, "needs a wrapped data key");
        Check(db, "UPDATE TenantKeys SET KekVersion=2, RewrappedAt=?, WrappedDataKey='bmV3LXdyYXA=', Version=Version+1 WHERE Id='k1'", true, "a KEK rotation rewraps the same data key under a new KEK version", [Now]);
        Check(db, "UPDATE TenantKeys SET KeyVersion=7 WHERE Id='k1'", false, "a key's version changed", null, "keeps its tenant, version, provider and creation time");
        Check(db, "UPDATE TenantKeys SET ProviderKind='Gcp' WHERE Id='k1'", false, "a key's provider changed", null, "keeps its tenant, version, provider and creation time");
        Check(db, "UPDATE TenantKeys SET CreatedAt='2020-01-01T00:00:00Z' WHERE Id='k1'", false, "a key's creation time changed", null, "keeps its tenant, version, provider and creation time");
        Check(db, "UPDATE TenantKeys SET TenantId='beta' WHERE Id='k1'", false, "a key moved to another tenant", null, "cannot move to another tenant");
        Check(db, "UPDATE TenantKeys SET TenantId='nobody' WHERE Id='k1'", false, "a key moved to a tenant that does not exist", null, "cannot move to another tenant");
        Check(db, "UPDATE TenantKeys SET TenantId='acme' WHERE Id='k1'", true, "a write that leaves the tenant alone is accepted", null);
        Check(db, "UPDATE TenantKeys SET Status='Retired', RetiredAt=?, Version=Version+1 WHERE Id='k1'", true, "the active key is retired", [Now]);
        Check(db, "UPDATE TenantKeys SET Status='Destroyed' WHERE Id='k1'", false, "a key marked destroyed while it still holds its wrapped key", null, "CHECK");
        Check(db, "UPDATE TenantKeys SET Status='Destroyed', WrappedDataKey='', DestroyedAt=?, DestroyedByUserId='rte', DestroyReason='tenant offboarded', Version=Version+1 WHERE Id='k1'", true, "a retired key is destroyed: wrapped key cleared, time, person and reason recorded", [Now]);
        Exec(db, "SELECT Status, WrappedDataKey, DestroyReason FROM TenantKeys WHERE Id='k1'");
        AssertTrue(string.Join("|", Rows(db, "SELECT Status, WrappedDataKey, DestroyReason FROM TenantKeys WHERE Id='k1'").Single()) == "Destroyed||tenant offboarded", "a destroyed key holds no wrapped key");
        Check(db, "UPDATE TenantKeys SET Status='Retired', RetiredAt=? WHERE Id='k1'", false, "a destroyed key brought back", [Now], "destroyed tenant key is final");
        Check(db, "UPDATE TenantKeys SET WrappedDataKey='cmVzdXJyZWN0ZWQ=' WHERE Id='k1'", false, "a destroyed key given a wrapped key again", null, "destroyed tenant key is final");
        Check(db, "UPDATE TenantKeys SET Version=Version+1 WHERE Id='k1'", false, "a destroyed key touched at all", null, "destroyed tenant key is final");
        Check(db, "DELETE FROM TenantKeys WHERE Id='k1'", false, "a destroyed key deleted", null, "never deleted");
        Check(db, "DELETE FROM TenantKeys WHERE Id='kb'", false, "an active key deleted", null, "never deleted");
        Check(db, "INSERT INTO TenantKeys(Id,TenantId,KeyVersion,ProviderKind,KmsKeyRef,KekVersion,WrappedDataKey,Status,CreatedAt,CreatedByUserId) VALUES(?,?,?,?,?,?,?,?,?,?)", true, "a new active key after the old one was destroyed", ["k3", "acme", 12, "Local", "ref", 1, "bmV3LWtleQ==", "Active", Now, "rte"]);
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", true, "a secret read is logged with its tenant, key, workspace and person", ["l1", "acme", "k3", "connector:Jira", "Read", "Ok", "rte", "wt", Now]);
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", true, "host-wide work is logged with no workspace, person or key", ["l2", "acme", null, "connector:Jira", "Shred", "Failed", null, null, Now]);
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "an operation outside the seven", ["lx", "acme", null, "connector:Jira", "Peek", "Ok", null, null, Now], "CHECK");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "an outcome outside Ok, Denied and Failed", ["lx", "acme", null, "connector:Jira", "Read", "Maybe", null, null, Now], "CHECK");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row that names no secret", ["lx", "acme", null, "", "Read", "Ok", null, null, Now], "CHECK");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row for a person who does not exist", ["lx", "acme", null, "connector:Jira", "Read", "Ok", "nobody", null, Now], "FOREIGN KEY");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row for a key that does not exist", ["lx", "acme", "nokey", "connector:Jira", "Read", "Ok", null, null, Now], "FOREIGN KEY");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row for a workspace that does not exist", ["lx", "acme", null, "connector:Jira", "Read", "Ok", null, "nowhere", Now], "FOREIGN KEY");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row for a tenant that does not exist is refused by the tenant rule before the foreign key", ["lx", "nobody", null, "connector:Jira", "Read", "Denied", null, null, Now], "must belong to an existing tenant");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row naming another tenant's key", ["lx", "beta", "k3", "connector:Jira", "Read", "Denied", null, null, Now], "cannot name the key of another tenant");
        Check(db, "INSERT INTO SecretAccessLog(Id,TenantId,KeyId,SecretName,Operation,Outcome,ActorUserId,WorkspaceId,OccurredAt) VALUES(?,?,?,?,?,?,?,?,?)", false, "a log row of Acme's workspace stamped with another tenant", ["lx", "beta", null, "connector:Jira", "Read", "Denied", null, "wt", Now], "must belong to the tenant of its workspace");
        Check(db, "UPDATE SecretAccessLog SET Outcome='Ok' WHERE Id='l2'", false, "a log row edited", null, "SecretAccessLog is append-only");
        Check(db, "UPDATE SecretAccessLog SET TenantId='beta' WHERE Id='l2'", false, "a log row moved to another tenant", null, "SecretAccessLog is append-only");
        Check(db, "DELETE FROM SecretAccessLog WHERE Id='l1'", false, "a log row deleted", null, "SecretAccessLog is append-only");
        Check(db, "DELETE FROM Tenants WHERE Id='acme'", false, "a tenant that holds keys and log rows deleted", null, "FOREIGN KEY");
        Exec(db, "PRAGMA index_info(IX_TenantKeys_Active)");
        AssertTrue((string)Rows(db, "SELECT group_concat(name) FROM pragma_index_info('IX_TenantKeys_Active')").Single()[0]! == "TenantId" && (string)Rows(db, "SELECT group_concat(name) FROM pragma_index_info('IX_SecretAccessLog_Tenant')").Single()[0]! == "TenantId,OccurredAt", "the two indexes exist: one active key per tenant, and the access log by tenant and time");
    }
    // <<< UPGRADE 030 <<<

    // >>> UPGRADE 031 (REOS-201): durable job queue, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Job_queue_rows_never_cross_tenants_and_a_finished_job_stays_finished()
    {
        const string TnMove = "cannot move to another tenant";
        const string Z = "2026-12-04T10:00:00Z";
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Now, Now);
        const string Jb = "INSERT INTO Jobs(Id,Type,Payload,IdempotencyKey,Status,RunAt,AttemptCount,MaxAttempts,LeaseOwner,LeaseExpiresAt,StartedAt,FinishedAt,LastError,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Job(string id, string type, string? key, string status, int attempts, string? owner, string? lease, string? finished, string? error, string tenant) =>
            [id, type, "{}", key, status, Z, attempts, 5, owner, lease, owner is null ? null : Z, finished, error, Now, tenant];
        Check(db, Jb, true, "a queued job of Acme", Job("j1", "email.pass", "k1", "Queued", 0, null, null, null, null, "acme"));
        Check(db, Jb, false, "the same key for the same type twice in a tenant", Job("j2", "email.pass", "k1", "Queued", 0, null, null, null, null, "acme"), "UNIQUE");
        Check(db, Jb, true, "the same key in another tenant", Job("j2", "email.pass", "k1", "Queued", 0, null, null, null, null, "globex"));
        Check(db, Jb, true, "the same key for another type", Job("j3", "export.render", "k1", "Queued", 0, null, null, null, null, "acme"));
        Check(db, Jb, false, "a running job with no lease", Job("j6", "x", null, "Running", 1, null, null, null, null, "acme"), "CHECK");
        Check(db, Jb, false, "a queued job holding a lease", Job("j6", "x", null, "Queued", 0, "host-a", Z, null, null, "acme"), "CHECK");
        Check(db, Jb, true, "a running job with its lease", Job("j6", "x", null, "Running", 1, "host-a:1", "2026-12-04T10:05:00Z", null, null, "acme"));
        Check(db, Jb, false, "a dead letter that says nothing about why", Job("j7", "x", null, "DeadLetter", 5, null, null, Z, null, "acme"), "CHECK");
        Check(db, Jb, true, "a dead letter with its reason", Job("j7", "x", null, "DeadLetter", 5, null, null, Z, "gave up", "acme"));
        Check(db, "UPDATE Jobs SET TenantId='globex' WHERE Id='j1'", false, "a job moved to another tenant", null, TnMove);
        Check(db, "UPDATE Jobs SET Type='export.render' WHERE Id='j1'", false, "a queued job turned into another type", null, "never change after it is queued");
        Check(db, "UPDATE Jobs SET IdempotencyKey='other' WHERE Id='j1'", false, "a queued job given another key", null, "never change after it is queued");
        Check(db, "UPDATE Jobs SET Status='Done', FinishedAt=? WHERE Id='j1'", true, "a job finished", [Z]);
        Check(db, "UPDATE Jobs SET Status='Queued', FinishedAt=NULL WHERE Id='j1'", false, "a finished job reopened", null, "cannot be reopened");
        Check(db, "UPDATE Jobs SET Status='Running', LeaseOwner='h', LeaseExpiresAt=?, FinishedAt=NULL WHERE Id='j7'", false, "a dead letter put straight back to running", [Z], "can only be requeued or discarded");
        Check(db, "UPDATE Jobs SET Status='Queued', AttemptCount=0, FinishedAt=NULL, LastError=NULL WHERE Id='j7'", true, "a dead letter requeued by a person");
        const string Sch = "INSERT INTO JobSchedules(Id,Name,Type,Payload,IntervalSeconds,NextRunAt,Enabled,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?)";
        Check(db, Sch, true, "a schedule", ["s1", "email.pass", "email.pass", "{}", 30, Z, 1, Now, "default"]);
        Check(db, Sch, false, "the same schedule name twice in a tenant", ["s2", "email.pass", "email.pass", "{}", 30, Z, 1, Now, "default"], "UNIQUE");
        Check(db, Sch, true, "the same schedule name in another tenant", ["s2", "email.pass", "email.pass", "{}", 30, Z, 1, Now, "acme"]);
        Check(db, "UPDATE JobSchedules SET TenantId='globex' WHERE Id='s2'", false, "a schedule moved to another tenant", null, TnMove);
    }
    // <<< UPGRADE 031 <<<

    // >>> UPGRADE 032 (REOS-172, D61): Microsoft 365, ported from tests/reference/test_schema.py. The database here is the one the EF migrations build. >>>
    [Fact]
    public void Microsoft365_settings_and_items_follow_consent_approval_and_the_switches()
    {
        const string TnMove = "cannot move to another tenant";
        string g1 = "a1b2c3d4-0000-4000-8000-000000000001", g2 = "a1b2c3d4-0000-4000-8000-000000000002", ch = "19:abc123@thread.tacv2", h = new('a', 64), h2 = new('b', 64);
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", Now);
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?)", Now);
        Exec(db, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30',?,?,'w2')", Now, Now);
        const string Mi = "INSERT INTO Microsoft365Items(Id,WorkspaceId,Target,SubjectType,SubjectId,ReleaseTrainId,Operation,ExternalId,CorrelationKey,DesiredValue,DesiredHash,AppliedHash,Status,ApprovedByUserId,ApprovedAt,AppliedAt,ClosedAt,CreatedAt) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] I(string id, string ws = "default", string target = "OutlookEvent", string type = "DeploymentWindow", string? subject = null, string? train = "t1", string op = "Create", string? ext = null, string? key = null,
            string value = "{\"subject\":\"R\"}", string? hash = null, string? applied = null, string status = "Pending", string? by = null, string? at = null, string? appliedAt = null, string? closed = null) =>
            [id, ws, target, type, subject ?? $"sub-{id}", train, op, ext, key ?? $"{id}-window@releasemgmt", value, hash ?? h, applied, status, by, at, appliedAt, closed, Now];
        Check(db, "INSERT INTO Microsoft365Settings(WorkspaceId) VALUES('default')", true, "a settings row defaults to write-back OFF with approval required and nothing connected");
        AssertTrue(string.Join("|", Rows(db, "SELECT WriteEnabled, RequireApproval, OutlookEnabled, TeamsEnabled, ConsentStatus FROM Microsoft365Settings").Single()) == "0|1|0|0|NotConnected", "the defaults: off, approval required, both targets off, not connected");
        Check(db, "UPDATE Microsoft365Settings SET WriteEnabled=1 WHERE WorkspaceId='default'", false, "write-back on without who and when", null, "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', OutlookEnabled=1, CalendarLabel='Releases' WHERE WorkspaceId='default'", false, "write-back on without a directory and an app", [Now], "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=? WHERE WorkspaceId='default'", false, "write-back on with nothing to write", [Now, g1, g2], "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=?, TeamsEnabled=1 WHERE WorkspaceId='default'", false, "posts switched on without a named team and channel", [Now, g1, g2], "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte', EntraTenantId=?, ClientId=?, OutlookEnabled=1 WHERE WorkspaceId='default'", false, "calendar writes switched on without a calendar label", [Now, g1, g2], "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET ClientId='not-a-guid' WHERE WorkspaceId='default'", false, "a client id that is not a GUID", null, "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET ChannelId='general' WHERE WorkspaceId='default'", false, "a channel id that is not a Teams thread id", null, "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET ConsentStatus='Maybe' WHERE WorkspaceId='default'", false, "a consent status outside the three", null, "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET ConsentStatus='Granted' WHERE WorkspaceId='default'", false, "consent granted with no time it was granted", null, "CHECK");
        Check(db, "UPDATE Microsoft365Settings SET WorkspaceId='w2' WHERE WorkspaceId='default'", false, "settings moved to another workspace", null, "cannot move to another workspace");
        Check(db, "UPDATE Microsoft365Settings SET TenantId='acme' WHERE WorkspaceId='default'", false, "settings moved to another tenant", null, TnMove);
        Check(db, "INSERT INTO Microsoft365Settings(WorkspaceId,TenantId) VALUES('w2','acme')", false, "settings of the EU workspace stamped with another tenant's id", null, "must belong to the tenant of its workspace");
        Check(db, "UPDATE Microsoft365Settings SET ConsentStatus='Granted', ConsentedAt=?, ConsentedByUserId='rte', EntraTenantId=?, ClientId=?, TeamsEnabled=1, TeamId=?, ChannelId=?, ChannelLabel='Release management / General' WHERE WorkspaceId='default'", true, "consent granted and a team and channel named (still switched off)", [Now, g1, g2, g1, ch]);
        Check(db, Mi, true, "a calendar event owed to Outlook starts Pending", I("m1", subject: "win1"));
        Check(db, Mi, true, "a release's target date is a calendar event too", I("m1d", type: "ReleaseTargetDate", subject: "t1", key: "t1-target@releasemgmt"));
        Check(db, Mi, false, "the same release window queued twice", I("m1b", subject: "win1"), "UNIQUE");
        Check(db, Mi, true, "the same subject id in another workspace is another row", I("m1c", ws: "w2", train: "tw2", subject: "win1"));
        Check(db, Mi, false, "a calendar subject sent to Teams", I("mx", target: "TeamsPost", type: "FreezeWindow"), "CHECK");
        Check(db, Mi, false, "an announcement written to the calendar", I("mx", type: "ReleaseAnnouncement"), "CHECK");
        Check(db, Mi, false, "a Teams post that is an Update", I("mx", target: "TeamsPost", type: "ReleaseAnnouncement", op: "Update", ext: "msg1"), "CHECK");
        Check(db, Mi, false, "an Update of an event Microsoft has never made", I("mx", op: "Update", subject: "win9"), "CHECK");
        Check(db, Mi, false, "a calendar event in the Sending state", I("mx", subject: "win9", status: "Sending", by: "rte", at: Now), "CHECK");
        Check(db, Mi, false, "a Pending item that carries an approval time", I("mx", subject: "win9", at: Now), "CHECK");
        Check(db, Mi, false, "an Applied item that does not hold what it was given", I("mx", subject: "win9", status: "Applied", by: "rte", at: Now, applied: h2, appliedAt: Now, ext: "ev1"), "CHECK");
        Check(db, Mi, false, "an item closed without being applied", I("mx", subject: "win9", closed: Now), "CHECK");
        Check(db, Mi, false, "a desired value that is not JSON", I("mx", subject: "win9", value: "not json"), "CHECK");
        Check(db, Mi, false, "an event of a release in another workspace", I("mx", subject: "win9", train: "tw2"), "release belongs to another workspace");
        Check(db, Mi, false, "an item written already Approved with no person while approval is required", I("mx", subject: "win9", status: "Approved", at: Now), "requires a person to approve");
        Check(db, "UPDATE Microsoft365Items SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='m1'", true, "a person approves the event", [Now]);
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", false, "applied while write-back is OFF", [Now], "switched off");
        Exec(db, "UPDATE Microsoft365Settings SET WriteEnabled=1, EnabledAt=?, EnabledByUserId='rte' WHERE WorkspaceId='default'", Now);
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", false, "an event sent while the calendar target is switched off", [Now], "target is switched off");
        Exec(db, "UPDATE Microsoft365Settings SET ConsentStatus='Revoked', OutlookEnabled=1, CalendarLabel='Release calendar' WHERE WorkspaceId='default'");
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", false, "applied after Microsoft revoked the consent", [Now], "consent is not granted");
        Exec(db, "UPDATE Microsoft365Settings SET ConsentStatus='Granted' WHERE WorkspaceId='default'");
        Check(db, Mi, true, "another event, still waiting for approval", I("m4", type: "FreezeWindow", subject: "fz4", train: null, key: "fz4-freeze@releasemgmt"));
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ApprovedByUserId='rm', ApprovedAt=? WHERE Id='m4'", false, "applied without ever being approved", [Now, Now], "sent only after it was approved");
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='ev1' WHERE Id='m1'", true, "an approved Create applied once consent and the target are on", [Now]);
        Check(db, "UPDATE Microsoft365Items SET ExternalId='ev2' WHERE Id='m1'", false, "the Microsoft id rewritten", null, "keeps what it is about, its key and its Microsoft id");
        Check(db, "UPDATE Microsoft365Items SET SubjectId='win2' WHERE Id='m1'", false, "an item pointed at another subject", null, "keeps what it is about, its key and its Microsoft id");
        Check(db, "UPDATE Microsoft365Items SET WorkspaceId='w2' WHERE Id='m1'", false, "an item moved to another workspace", null, "cannot move to another workspace");
        Check(db, "UPDATE Microsoft365Items SET TenantId='acme' WHERE Id='m1'", false, "an item moved to another tenant", null, TnMove);
        Check(db, "UPDATE Microsoft365Items SET Operation='Update', Status='Pending', ApprovedAt=NULL, ApprovedByUserId=NULL, DesiredHash=?, DesiredValue='{\"subject\":\"R2\"}' WHERE Id='m1'", true, "a moved date is queued as an Update, Pending again", [h2]);
        Check(db, "UPDATE Microsoft365Items SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", false, "approved with no person while approval is required", [Now], "requires a person to approve");
        Exec(db, "UPDATE Microsoft365Settings SET RequireApproval=0 WHERE WorkspaceId='default'");
        Check(db, "UPDATE Microsoft365Items SET Status='Approved', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", true, "approved with no person once approval is switched off", [Now]);
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=? WHERE Id='m1'", true, "the Update is applied", [Now]);
        Check(db, "UPDATE Microsoft365Items SET Operation='Delete', Status='Approved', DesiredHash=?, DesiredValue='{}', ApprovedAt=?, ApprovedByUserId=NULL WHERE Id='m1'", true, "the subject is gone: a Delete is queued and approved", [h, Now]);
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ClosedAt=? WHERE Id='m1'", true, "the Delete is applied: the item is closed", [Now, Now]);
        Check(db, "UPDATE Microsoft365Items SET Operation='Update', Status='Approved' WHERE Id='m1'", false, "a closed item written again", null, "closed Microsoft 365 item is not written again");
        Exec(db, "UPDATE Microsoft365Settings SET RequireApproval=1 WHERE WorkspaceId='default'");
        Check(db, Mi, true, "an announcement queued for the channel", I("p1", target: "TeamsPost", type: "ReleaseAnnouncement", subject: "ann1", key: "releaseos:post:ann1"));
        Check(db, "UPDATE Microsoft365Items SET Status='Sending', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='p1'", false, "a post put in flight without approval", [Now], "sent only after it was approved");
        Check(db, "UPDATE Microsoft365Items SET Status='Approved', ApprovedByUserId='rm', ApprovedAt=? WHERE Id='p1'", true, "a person approves the post", [Now]);
        Check(db, "UPDATE Microsoft365Items SET Status='Sending' WHERE Id='p1'", true, "the post is in flight");
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='msg1' WHERE Id='p1'", false, "a post applied but not closed (it is made once)", [Now], "CHECK");
        Check(db, "UPDATE Microsoft365Items SET Status='Applied', AppliedHash=DesiredHash, AppliedAt=?, ExternalId='msg1', ClosedAt=? WHERE Id='p1'", true, "the post is made and closed", [Now, Now]);
        Check(db, "UPDATE Microsoft365Items SET Status='Failed', LastError='again' WHERE Id='p1'", false, "a made post written again", null, "closed Microsoft 365 item is not written again");
        Exec(db, "UPDATE Microsoft365Settings SET TeamsEnabled=0 WHERE WorkspaceId='default'");
        Check(db, Mi, true, "an approval request queued for the channel", I("p2", target: "TeamsPost", type: "ApprovalRequest", subject: "apr1", key: "releaseos:post:apr1", status: "Approved", by: "rm", at: Now));
        Check(db, "UPDATE Microsoft365Items SET Status='Sending' WHERE Id='p2'", false, "a post sent while the Teams target is switched off", null, "target is switched off");
        Check(db, "INSERT INTO SyncAlerts(Id,SourceSystem,Kind,Fingerprint,ErrorMessage,FirstOccurredAt,LastOccurredAt) VALUES('al32','SyncEngine','AuthFailed','fp32','Microsoft 365 refused the refresh token: consent may have been revoked',?,?)", true, "a revoked consent can be raised as an alert", [Now, Now]);
    }
    // <<< UPGRADE 032 <<<

    // >>> UPGRADE 033 (REOS-173): Slack app, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Slack_connection_is_opt_in_a_disabled_connector_sends_nothing_and_links_messages_and_events_never_move()
    {
        const string TnMove = "cannot move to another tenant", TnInsert = "must belong to the tenant of its workspace", WsMove = "cannot move to another workspace";
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Now, Now);
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod',?,'acme'),('wb','Acme test','acme-test',?,'acme'),('wg','Globex','globex',?,'globex')", Now, Now, Now);
        Exec(db, "INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme'),('ug','g@globex.example','Globex RTE','RTE','globex')");
        const string Sc = "INSERT INTO SlackConnections(Id,WorkspaceId,SlackTeamId,SlackTeamName,BotUserId,Status,AnnouncementChannelId,AnnouncementChannelName,CredentialsSetAt,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)";
        object?[] Conn(string id, string ws, string team, string? bot, string status, string? chan, string? at, string by, string tenant) => [id, ws, team, "Slack", bot, status, chan, chan is null ? null : "announcements", at, by, Now, tenant];
        Check(db, Sc, true, "a connection starts Disabled", Conn("c1", "wa", "T01ACME", null, "Disabled", null, null, "ua", "acme"));
        AssertTrue(Rows(db, "SELECT Status, CredentialVersion, Version FROM SlackConnections WHERE Id='c1'").Single().SequenceEqual(new object?[] { "Disabled", 1L, 1L }), "a new connection is Disabled (opt-in) at credential version 1");
        Check(db, Sc, false, "a second live connection for the same workspace", Conn("c2", "wa", "T02ACME", null, "Disabled", null, null, "ua", "acme"), "UNIQUE");
        Check(db, Sc, false, "the same Slack workspace connected twice", Conn("c2", "wb", "T01ACME", null, "Disabled", null, null, "ua", "acme"), "UNIQUE");
        Check(db, Sc, true, "an Active connection with verified credentials", Conn("c2", "wb", "T02ACME", "U0BOT2", "Active", "C0ANN", Now, "ua", "acme"));
        Check(db, Sc, false, "an Active connection whose credentials were never verified", Conn("c3", "wg", "T03GLOBEX", null, "Active", null, null, "ug", "globex"), "CHECK");
        Check(db, Sc, false, "a connection of Globex stamped into Acme's workspace", Conn("c3", "wa", "T03GLOBEX", null, "Disabled", null, null, "ug", "globex"), TnInsert);
        Check(db, Sc, true, "a connection of Globex in Globex's workspace", Conn("c3", "wg", "T03GLOBEX", null, "Disabled", null, null, "ug", "globex"));
        Check(db, "UPDATE SlackConnections SET WorkspaceId='wb' WHERE Id='c1'", false, "a connection moved to another workspace", null, WsMove);
        Check(db, "UPDATE SlackConnections SET TenantId='globex' WHERE Id='c1'", false, "a connection moved to another tenant", null, TnMove);
        Check(db, "UPDATE SlackConnections SET SlackTeamId='T09OTHER' WHERE Id='c1'", false, "a connection pointed at another Slack workspace", null, "keeps its Slack workspace");
        Check(db, "UPDATE SlackConnections SET Status='Active', BotUserId='U0BOT1', CredentialsSetAt=?, CredentialVersion=2, Version=2 WHERE Id='c1'", true, "a connection verified and enabled", [Now]);
        Check(db, "UPDATE SlackConnections SET Status='Revoked' WHERE Id='c2'", true, "a connection revoked");
        Check(db, "UPDATE SlackConnections SET Status='Active' WHERE Id='c2'", false, "a revoked connection brought back", null, "revoked Slack connection is final");
        Check(db, Sc, true, "the Slack workspace of a revoked connection connected again as a new connection", Conn("c4", "wb", "T02ACME", null, "Disabled", null, null, "ua", "acme"));
        const string Su = "INSERT INTO SlackUserLinks(Id,WorkspaceId,ConnectionId,SlackUserId,UserId,VerifiedEmail,Status,LinkedAt,TenantId) VALUES(?,?,?,?,?,?,'Active',?,?)";
        Check(db, Su, true, "a Slack user linked to an Acme person", ["l1", "wa", "c1", "U0ALICE", "ua", "a@acme.example", Now, "acme"]);
        Check(db, Su, false, "the same Slack user linked twice at once", ["l2", "wa", "c1", "U0ALICE", "ua", "a@acme.example", Now, "acme"], "UNIQUE");
        Check(db, Su, false, "a link of another workspace to this connection", ["l2", "wb", "c1", "U0BOB", "ua", "a@acme.example", Now, "acme"], "belongs to another workspace");
        Check(db, Su, false, "a link to a person of another tenant", ["l2", "wa", "c1", "U0BOB", "ug", "g@globex.example", Now, "acme"], "own tenant");
        Check(db, "UPDATE SlackUserLinks SET WorkspaceId='wb' WHERE Id='l1'", false, "a link moved to another workspace", null, WsMove);
        Check(db, "UPDATE SlackUserLinks SET TenantId='globex' WHERE Id='l1'", false, "a link moved to another tenant", null, TnMove);
        Check(db, "UPDATE SlackUserLinks SET UserId='rte' WHERE Id='l1'", false, "a link handed to another person", null, "keeps its Slack user and its person");
        Check(db, "UPDATE SlackUserLinks SET Status='Revoked', RevokedAt=?, RevokedByUserId='ua', Version=2 WHERE Id='l1'", true, "a link revoked", [Now]);
        Check(db, "UPDATE SlackUserLinks SET Status='Active', RevokedAt=NULL WHERE Id='l1'", false, "a revoked link reactivated", null, "revoked Slack link is final");
        Check(db, Su, true, "the same Slack user linked again after the first link was revoked", ["l3", "wa", "c1", "U0ALICE", "ua", "a@acme.example", Now, "acme"]);
        const string Sm = "INSERT INTO SlackMessages(Id,WorkspaceId,ConnectionId,Kind,ChannelId,ChannelName,SubjectType,SubjectId,Text,CreatedByUserId,CreatedAt,TenantId) VALUES(?,?,?,?,'C0ANN','announcements',?,?,'hello','ua',?,?)";
        Check(db, Sm, true, "an announcement queued for an Active connection", ["m1", "wa", "c1", "Announcement", null, null, Now, "acme"]);
        Check(db, Sm, false, "a message queued for a Disabled connection", ["m2", "wg", "c3", "Announcement", null, null, Now, "globex"], "sends nothing");
        Check(db, Sm, false, "a message queued for a Revoked connection", ["m2", "wb", "c2", "Announcement", null, null, Now, "acme"], "sends nothing");
        Check(db, Sm, false, "a message of another workspace on this connection", ["m2", "wb", "c1", "Announcement", null, null, Now, "acme"], "belongs to another workspace");
        Check(db, Sm, false, "a message stamped with another tenant", ["m2", "wa", "c1", "Announcement", null, null, Now, "globex"], TnInsert);
        Check(db, Sm, false, "an approval prompt with no approval to decide", ["m2", "wa", "c1", "ApprovalPrompt", null, null, Now, "acme"], "CHECK");
        Check(db, Sm, true, "an approval prompt for an approval", ["m3", "wa", "c1", "ApprovalPrompt", "Approval", "ap1", Now, "acme"]);
        Check(db, "UPDATE SlackMessages SET WorkspaceId='wb' WHERE Id='m1'", false, "a message moved to another workspace", null, WsMove);
        Check(db, "UPDATE SlackMessages SET TenantId='globex' WHERE Id='m1'", false, "a message moved to another tenant", null, TnMove);
        Check(db, "UPDATE SlackMessages SET Text='something else' WHERE Id='m1'", false, "a queued message reworded after it was confirmed", null, "never change after it is queued");
        Check(db, "UPDATE SlackMessages SET ChannelId='C0ELSE' WHERE Id='m1'", false, "a queued message sent to another channel after it was confirmed", null, "never change after it is queued");
        Check(db, "UPDATE SlackMessages SET Status='Sent', SlackTs='1733310000.000100', SentAt=?, AttemptCount=1, Version=2 WHERE Id='m1'", true, "a message sent", [Now]);
        Check(db, "UPDATE SlackMessages SET Status='Queued', SlackTs=NULL, SentAt=NULL WHERE Id='m1'", false, "a sent message queued again", null, "sent Slack message is final");
        Check(db, "UPDATE SlackMessages SET Status='Failed', LastError='channel_not_found' WHERE Id='m3'", true, "a message that could not be delivered");
        Check(db, "UPDATE SlackMessages SET Status='Queued', Version=3 WHERE Id='m3'", true, "a failed message queued again by a person");
        const string Se = "INSERT INTO SlackEvents(Id,WorkspaceId,ConnectionId,EventKey,Kind,SlackUserId,BodySha256,Status,RefusalGuard,ReceivedAt,TenantId) VALUES(?,?,?,?,'Interaction','U0ALICE',?,?,?,?,?)";
        var sha = new string('a', 64);
        Check(db, Se, true, "a verified button press recorded", ["e1", "wa", "c1", "1337.42.abc", sha, "Processed", null, Now, "acme"]);
        Check(db, Se, false, "the same Slack id twice on a connection", ["e2", "wa", "c1", "1337.42.abc", sha, "Processed", null, Now, "acme"], "UNIQUE");
        Check(db, Se, true, "a refusal recorded with its guard", ["e2", "wa", "c1", "1337.43.abc", sha, "Refused", "SlackUserNotMapped", Now, "acme"]);
        Check(db, Se, false, "a refusal with no guard", ["e3", "wa", "c1", "1337.44.abc", sha, "Refused", null, Now, "acme"], "CHECK");
        Check(db, Se, false, "an event of another workspace on this connection", ["e3", "wb", "c1", "1337.44.abc", sha, "Processed", null, Now, "acme"], "belongs to another workspace");
        Check(db, Se, false, "an event stamped with another tenant", ["e3", "wa", "c1", "1337.44.abc", sha, "Processed", null, Now, "globex"], TnInsert);
        Check(db, "UPDATE SlackEvents SET DuplicateCount=1, Version=2 WHERE Id='e1'", true, "a repeat counted");
        Check(db, "UPDATE SlackEvents SET WorkspaceId='wb' WHERE Id='e1'", false, "an event moved to another workspace", null, WsMove);
        Check(db, "UPDATE SlackEvents SET TenantId='globex' WHERE Id='e1'", false, "an event moved to another tenant", null, TnMove);
        Check(db, "UPDATE SlackEvents SET BodySha256=? WHERE Id='e1'", false, "an event given another body hash", [new string('b', 64)], "never changes who sent it");
        Check(db, "UPDATE SlackEvents SET Status='Refused', RefusalGuard='X' WHERE Id='e1'", false, "a processed event turned into a refusal afterwards", null, "recorded once");
        AssertTrue(Count(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Slack_%' OR name LIKE 'trg_Ws_Slack%' OR name LIKE 'trg_Tn_Slack%')") == 25, "the Slack tables carry 25 triggers");
    }
    // <<< UPGRADE 033 <<<

    // >>> UPGRADE 034 (REOS-171): GitHub deployment protection rule, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void GitHub_protection_rule_is_read_only_on_gates_approval_needs_a_certified_gate_and_decisions_are_kept()
    {
        const string TnMove = "cannot move to another tenant", WsMove = "cannot move to another workspace", Approved = "approved only while its gate is Certified or Waived";
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu',?)", Now);
        Exec(db, "INSERT INTO GitHubInstallations(Id,WorkspaceId,InstallationId,AppId,AccountLogin,Status,GrantedPermissions,CreatedByUserId,CreatedAt) VALUES('gi1','default',1001,55,'acme','Active','{\"metadata\":\"read\"}','rte',?),('gi2','w2',1002,55,'acme','Active','{\"metadata\":\"read\"}','rte',?)", Now, Now);
        Exec(db, "INSERT INTO GitHubRepositories(Id,WorkspaceId,InstallationRowId,FullName,CreatedByUserId,CreatedAt) VALUES('gr1','default','gi1','acme/shop','rte',?),('gr2','w2','gi2','acme/eu','rte',?),('gr3','default','gi1','acme/old','rte',?)", Now, Now, Now);
        Exec(db, "UPDATE GitHubRepositories SET Status='Unlinked' WHERE Id='gr3'");
        const string Pa = "INSERT INTO GitHubProtectionApps(Id,WorkspaceId,AppId,Status,CredentialsSetAt,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,'rte',?)";
        Check(db, Pa, true, "a protection App starts Disabled with no credentials", ["pa1", "default", 777, "Disabled", null, Now]);
        AssertTrue(Rows(db, "SELECT Status, CredentialVersion, Version FROM GitHubProtectionApps WHERE Id='pa1'").Single().SequenceEqual(new object?[] { "Disabled", 1L, 1L }), "a new App is Disabled (opt-in) at credential version 1");
        Check(db, Pa, false, "a second live App for the same workspace", ["pa2", "default", 778, "Disabled", null, Now], "UNIQUE");
        Check(db, Pa, false, "an Active App with no credentials stored", ["pa2", "w2", 778, "Active", null, Now], "CHECK");
        Check(db, Pa, true, "another workspace with its own App", ["pa2", "w2", 778, "Active", Now, Now]);
        Check(db, "UPDATE GitHubProtectionApps SET WorkspaceId='w2' WHERE Id='pa1'", false, "an App moved to another workspace", null, WsMove);
        Check(db, "UPDATE GitHubProtectionApps SET TenantId='globex' WHERE Id='pa1'", false, "an App moved to another tenant", null, TnMove);
        Check(db, "UPDATE GitHubProtectionApps SET AppId=999 WHERE Id='pa1'", false, "an App connection pointed at another GitHub App", null, "keeps its GitHub App");
        Check(db, "UPDATE GitHubProtectionApps SET Status='Active', CredentialsSetAt=?, CredentialVersion=2, Version=2 WHERE Id='pa1'", true, "an App enabled once its credentials are stored", [Now]);

        const string Pr = "INSERT INTO GitHubProtectionRules(Id,WorkspaceId,AppRowId,RepositoryId,EnvironmentName,GateName,Status,CreatedByUserId,CreatedAt) VALUES(?,?,?,?,?,?,?,'rte',?)";
        Check(db, Pr, true, "a rule for the production environment", ["pr1", "default", "pa1", "gr1", "production", "Code Freeze", "Active", Now]);
        Check(db, Pr, false, "the same environment spelled in another case", ["pr2", "default", "pa1", "gr1", "PRODUCTION", "Code Freeze", "Active", Now], "UNIQUE");
        Check(db, Pr, false, "an environment name with a leading space", ["pr3", "default", "pa1", "gr1", " qa", "Code Freeze", "Active", Now], "CHECK");
        Check(db, Pr, false, "a rule of another workspace's App", ["pr3", "w2", "pa1", "gr2", "qa", "Code Freeze", "Active", Now], "App belongs to another workspace");
        Check(db, Pr, false, "a rule for another workspace's repository", ["pr3", "default", "pa1", "gr2", "qa", "Code Freeze", "Active", Now], "repository belongs to another workspace");
        Check(db, Pr, false, "a rule for an unlinked repository", ["pr3", "default", "pa1", "gr3", "qa", "Code Freeze", "Active", Now], "repository that is linked");
        Check(db, "UPDATE GitHubProtectionRules SET EnvironmentName='qa' WHERE Id='pr1'", false, "a rule pointed at another environment", null, "keeps its environment");
        Check(db, "UPDATE GitHubProtectionRules SET RepositoryId='gr2' WHERE Id='pr1'", false, "a rule moved to another repository", null, WsMove);
        Check(db, "UPDATE GitHubProtectionRules SET Status='Removed', Version=2 WHERE Id='pr1'", true, "a rule removed");
        Check(db, "UPDATE GitHubProtectionRules SET Status='Active' WHERE Id='pr1'", false, "a removed rule brought back", null, "removed protection rule is final");
        Check(db, Pr, true, "the environment added again as a new rule", ["pr4", "default", "pa1", "gr1", "production", "Code Freeze", "Active", Now]);

        const string Pd = "INSERT INTO GitHubProtectionDecisions(Id,WorkspaceId,AppRowId,RuleId,DeliveryId,DeploymentId,RunId,InstallationId,Repository,EnvironmentName,Ref,Sha,ReleaseTrainId,GateId,GateName,GateStatusSeen,State,Reason,Comment,CallbackStatus,LastError,ReceivedAt,DecidedAt,CallbackAt) VALUES(?,?,?,?,?,?,?,1001,'acme/shop','production','v4.5.0',?,?,?,?,?,?,?,?,?,?,?,?,?)";
        var sha = new string('a', 40);
        object?[] Held(string id, string delivery, string? gateStatus = "Pending") => [id, "default", "pa1", "pr4", delivery, 501, 9001, sha, "t1", "g1", "Code Freeze", gateStatus, "Held", "Waiting for the Code Freeze gate", null, "None", null, Now, null, null];
        Check(db, Pd, true, "a deployment held while its gate is Pending", Held("d1", "del-1"));
        Check(db, Pd, false, "the same GitHub delivery twice", Held("d2", "del-1"), "UNIQUE");
        Check(db, Pd, false, "a held deployment whose gate is already Certified", Held("d2", "del-2", "Certified"), "CHECK");
        Check(db, Pd, false, "a rejection with no comment for GitHub", [ "d2", "default", "pa1", "pr4", "del-2", 502, 9002, sha, "t1", "g1", "Code Freeze", "Failed", "Rejected", "The gate failed", null, "Pending", null, Now, Now, null ], "CHECK");
        Check(db, Pd, true, "a deployment rejected because its gate Failed", [ "d2", "default", "pa1", "pr4", "del-2", 502, 9002, sha, "t1", "g1", "Code Freeze", "Failed", "Rejected", "The gate failed", "ReleaseOS rejected this deployment", "Pending", null, Now, Now, null ]);
        Check(db, Pd, false, "an approval while the gate is still Pending", [ "d3", "default", "pa1", "pr4", "del-3", 503, 9003, sha, "t1", "g1", "Code Freeze", "Certified", "Approved", "ok", "ok", "Pending", null, Now, Now, null ], Approved);
        Check(db, "UPDATE GitHubProtectionDecisions SET DeliveryId='del-9' WHERE Id='d1'", false, "a decision given another delivery id", null, "never changes what GitHub asked");
        Check(db, "UPDATE GitHubProtectionDecisions SET WorkspaceId='w2' WHERE Id='d1'", false, "a decision moved to another workspace", null, WsMove);
        Check(db, "UPDATE GitHubProtectionDecisions SET TenantId='globex' WHERE Id='d1'", false, "a decision moved to another tenant", null, TnMove);
        Check(db, "UPDATE GitHubProtectionDecisions SET GateId='g2' WHERE Id='d1'", false, "a held deployment pointed at another gate", null, "keeps the release and gate it waits for");
        Check(db, "UPDATE GitHubProtectionDecisions SET State='Approved', Comment='ok', DecidedAt=?, GateStatusSeen='Certified', CallbackStatus='Pending', Version=2 WHERE Id='d1'", false, "a held deployment approved while the gate is not Certified", [Now], Approved);
        DoneTask(db, "k1", "rte");
        Check(db, "UPDATE StageGates SET Status='InProgress' WHERE Id='g1'", true, "the gate is started by a person");
        Check(db, Certify("g1", "rte", "2026-10-22T17:05:00Z"), true, "the gate is certified by a person through the lifecycle rules (the protection rule never does this)");
        Check(db, "UPDATE GitHubProtectionDecisions SET State='Approved', Comment='ReleaseOS approved. https://reos.example/releases/t1', DecidedAt=?, GateStatusSeen='Certified', Reason='The gate is Certified', CallbackStatus='Pending', Version=2 WHERE Id='d1'", true, "the held deployment approved once its gate is Certified", [Now]);
        Check(db, "UPDATE GitHubProtectionDecisions SET State='Rejected' WHERE Id='d1'", false, "an approved deployment turned into a rejection", null, "decision that was made is final");
        Check(db, "UPDATE GitHubProtectionDecisions SET Reason='other' WHERE Id='d2'", false, "the reason of a rejection rewritten", null, "decision that was made is final");
        Check(db, "UPDATE GitHubProtectionDecisions SET CallbackStatus='Sent', CallbackAttempts=1, CallbackAt=?, Version=3 WHERE Id='d1'", true, "the answer to GitHub recorded as sent", [Now]);
        Check(db, "DELETE FROM GitHubProtectionDecisions WHERE Id='d1'", false, "a decision deleted", null, "never deleted");
        Check(db, "UPDATE GitHubProtectionApps SET Status='Disabled', Version=3 WHERE Id='pa1'", true, "an App disabled");
        Check(db, Pd, false, "a decision recorded for a disabled App", [ "d6", "default", "pa1", "pr4", "del-6", 506, 9006, sha, null, null, null, null, "Rejected", "x", "x", "Pending", null, Now, Now, null ], "decides nothing");
        Check(db, "UPDATE GitHubProtectionApps SET Status='Revoked', Version=4 WHERE Id='pa1'", true, "an App revoked");
        Check(db, "UPDATE GitHubProtectionApps SET Status='Active' WHERE Id='pa1'", false, "a revoked App brought back", null, "revoked protection App is final");
        Check(db, Pr, false, "a rule added for a revoked App", ["pr5", "default", "pa1", "gr1", "qa", "Code Freeze", "Active", Now], "not revoked");
        AssertTrue(Count(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_GitHubProtection_%' OR name LIKE 'trg_Ws_GitHubProtection%' OR name LIKE 'trg_Tn_GitHubProtection%')") == 23, "the protection tables carry 23 triggers");
    }
    // <<< UPGRADE 034 <<<

    // >>> UPGRADE 035 (REOS-203, D57): plans, entitlements and billing, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Billing_one_live_subscription_per_tenant_canceled_and_paid_are_final_what_was_sold_never_changes_events_are_recorded_once_and_nothing_is_deleted()
    {
        const string TnMove = "cannot move to another tenant";
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Now, Now);
        Exec(db, "INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod',?,'acme'),('wg','Globex','globex',?,'globex')", Now, Now);
        const string Ts = "INSERT INTO TenantSubscriptions(Id,PlanKey,Status,TrialEndsAt,GraceEndsAt,CanceledAt,CreatedAt,TenantId) VALUES(?,?,?,?,?,?,?,?)";
        Check(db, Ts, true, "a trial subscription for Acme", ["s1", "team", "Trialing", "2026-11-03T14:00:00Z", null, null, Now, "acme"]);
        Check(db, Ts, false, "a second live subscription for Acme", ["s2", "business", "Active", null, null, null, Now, "acme"], "UNIQUE");
        Check(db, Ts, false, "a trial with no end", ["s2", "team", "Trialing", null, null, null, Now, "globex"], "CHECK");
        Check(db, Ts, false, "a past-due subscription with no grace end", ["s2", "team", "PastDue", null, null, null, Now, "globex"], "CHECK");
        Check(db, Ts, false, "a subscription of a tenant that does not exist", ["s2", "team", "Active", null, null, null, Now, "initech"], "existing tenant");
        Check(db, Ts, true, "an active subscription for Globex", ["s3", "business", "Active", null, null, null, Now, "globex"]);
        Check(db, "UPDATE TenantSubscriptions SET TenantId='globex' WHERE Id='s1'", false, "a subscription moved to another tenant", null, TnMove);
        Check(db, "UPDATE TenantSubscriptions SET Status='Canceled', CanceledAt=? WHERE Id='s3'", true, "a subscription canceled", [Now]);
        Check(db, "UPDATE TenantSubscriptions SET Status='Active', CanceledAt=NULL WHERE Id='s3'", false, "a canceled subscription brought back", null, "canceled subscription is final");
        Check(db, Ts, true, "Globex subscribes again as a new subscription", ["s4", "team", "Active", null, null, null, Now, "globex"]);
        Check(db, "DELETE FROM TenantSubscriptions WHERE Id='s3'", false, "a subscription deleted", null, "kept for the record");

        const string Ao = "INSERT INTO TenantAddOns(Id,SubscriptionId,ModuleKey,AddedAt,TenantId) VALUES(?,?,?,?,?)";
        Check(db, Ao, true, "the CAB add-on on Acme's subscription", ["a1", "s1", "cab", Now, "acme"]);
        Check(db, Ao, false, "the same add-on twice at once", ["a2", "s1", "cab", Now, "acme"], "UNIQUE");
        Check(db, Ao, false, "an add-on stamped with another tenant than its subscription", ["a2", "s1", "ai", Now, "globex"], "subscription belongs to another tenant");
        Check(db, Ao, false, "an add-on on a canceled subscription", ["a2", "s3", "ai", Now, "globex"], "canceled subscription cannot take an add-on");
        Check(db, "UPDATE TenantAddOns SET ModuleKey='ai' WHERE Id='a1'", false, "an add-on turned into another module", null, "keeps its subscription and its module");
        Check(db, "UPDATE TenantAddOns SET TenantId='globex' WHERE Id='a1'", false, "an add-on moved to another tenant", null, TnMove);
        Check(db, "UPDATE TenantAddOns SET Status='Canceled', CanceledAt=? WHERE Id='a1'", true, "an add-on canceled", [Now]);
        Check(db, "UPDATE TenantAddOns SET Status='Active', CanceledAt=NULL WHERE Id='a1'", false, "a canceled add-on brought back", null, "canceled add-on is final");
        Check(db, Ao, true, "the add-on added again as a new add-on", ["a3", "s1", "cab", Now, "acme"]);
        Check(db, "DELETE FROM TenantAddOns WHERE Id='a3'", false, "an add-on deleted", null, "kept for the record");

        const string Bi = "INSERT INTO BillingInvoices(Id,SubscriptionId,ProviderInvoiceRef,Kind,ItemKey,TargetWorkspaceId,Description,AmountCents,Currency,Status,IssuedAt,PaidAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)";
        Check(db, Bi, true, "a plan invoice", ["i1", "s1", "in_1", "Plan", "team", null, "Team, annual", 600000, "USD", "Open", Now, null, "acme"]);
        Check(db, Bi, false, "the same provider invoice twice", ["i2", "s1", "in_1", "Plan", "team", null, "Team, annual", 600000, "USD", "Open", Now, null, "acme"], "UNIQUE");
        Check(db, Bi, true, "a credit pack invoice for a workspace of the tenant", ["i2", "s1", "in_2", "CreditPack", "pack-500", "wa", "500 AI credits", 5000, "USD", "Open", Now, null, "acme"]);
        Check(db, Bi, false, "a credit pack for another tenant's workspace", ["i3", "s1", "in_3", "CreditPack", "pack-500", "wg", "500 AI credits", 5000, "USD", "Open", Now, null, "acme"], "workspace of the subscribing tenant");
        Check(db, Bi, false, "a credit pack with no workspace", ["i3", "s1", "in_3", "CreditPack", "pack-500", null, "500 AI credits", 5000, "USD", "Open", Now, null, "acme"], "CHECK");
        Check(db, Bi, false, "an invoice stamped with another tenant than its subscription", ["i3", "s1", "in_3", "Plan", "team", null, "Team", 1, "USD", "Open", Now, null, "globex"], "subscription belongs to another tenant");
        Check(db, Bi, false, "an invoice with a negative amount", ["i3", "s1", "in_3", "Plan", "team", null, "Team", -1, "USD", "Open", Now, null, "acme"], "CHECK");
        Check(db, Bi, false, "a paid invoice with no payment time", ["i3", "s1", "in_3", "Plan", "team", null, "Team", 1, "USD", "Paid", Now, null, "acme"], "CHECK");
        Check(db, "UPDATE BillingInvoices SET AmountCents=1 WHERE Id='i1'", false, "an invoice repriced after it was issued", null, "never change after it is issued");
        Check(db, "UPDATE BillingInvoices SET TenantId='globex' WHERE Id='i1'", false, "an invoice moved to another tenant", null, TnMove);
        Check(db, "UPDATE BillingInvoices SET Status='Failed', Version=2 WHERE Id='i1'", true, "an invoice whose payment failed");
        Check(db, "UPDATE BillingInvoices SET Status='Paid', PaidAt=?, Version=3 WHERE Id='i1'", true, "the same invoice paid after a retry", [Now]);
        Check(db, "UPDATE BillingInvoices SET Status='Void', PaidAt=NULL WHERE Id='i1'", false, "a paid invoice voided", null, "paid invoice is final");
        Check(db, "DELETE FROM BillingInvoices WHERE Id='i1'", false, "an invoice deleted", null, "kept for the record");

        const string Be = "INSERT INTO BillingEvents(Id,SubscriptionId,ProviderKey,EventId,EventType,BodySha256,Status,Outcome,ReceivedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?,?)";
        var sha = new string('c', 64);
        Check(db, Be, true, "a verified provider event recorded", ["e1", "s1", "sandbox", "evt_1", "invoice.paid", sha, "Applied", "Invoice in_1 paid", Now, "acme"]);
        Check(db, Be, false, "the same provider event twice", ["e2", "s1", "sandbox", "evt_1", "invoice.paid", sha, "Applied", null, Now, "acme"], "UNIQUE");
        Check(db, Be, true, "a refused event that named nothing of the tenant's", ["e3", null, "sandbox", "evt_2", "invoice.paid", sha, "Refused", "No such subscription", Now, "acme"]);
        Check(db, Be, false, "a refusal with no reason", ["e4", null, "sandbox", "evt_3", "invoice.paid", sha, "Refused", null, Now, "acme"], "CHECK");
        Check(db, Be, false, "an event stamped with another tenant than its subscription", ["e4", "s1", "sandbox", "evt_3", "invoice.paid", sha, "Applied", null, Now, "globex"], "subscription belongs to another tenant");
        Check(db, "UPDATE BillingEvents SET Status='Ignored' WHERE Id='e1'", false, "an event outcome edited afterwards", null, "recorded billing event never changes");
        Check(db, "DELETE FROM BillingEvents WHERE Id='e1'", false, "an event deleted", null, "kept for the record");
        AssertTrue(Count(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Bill_%' OR name LIKE 'trg_Tn_TenantSubscriptions%' OR name LIKE 'trg_Tn_TenantAddOns%' OR name LIKE 'trg_Tn_BillingInvoices%' OR name LIKE 'trg_Tn_BillingEvents%')") == 21, "the billing tables carry 21 triggers");
    }
    // <<< UPGRADE 035 <<<

    // >>> UPGRADE 036 (REOS-205): tenant export, deletion and offboarding, ported from tests/reference/test_schema.py. >>>
    [Fact]
    public void Offboarding_a_deletion_needs_a_recorded_request_the_retention_period_and_no_hold_audit_is_kept_finished_things_are_final_a_certificate_only_for_a_deleted_offboarding_and_nothing_is_deleted()
    {
        const string TnMove = "cannot move to another tenant";
        var h = new string('a', 64);
        using var db = fx.Fresh();
        Exec(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme',?),('globex','Globex','globex',?)", Now, Now);
        const string Ob = "INSERT INTO TenantOffboardings(Id,Status,Region,RetentionDays,BackupWindowDays,AuditRetentionYears,RequestedByUserId,RequestedAt,TenantId) VALUES(?,?,?,?,?,?,?,?,?)";
        Check(db, Ob, true, "an offboarding opened for Acme", ["o1", "Open", "eu", 30, 35, 7, "u1", Now, "acme"]);
        Check(db, Ob, false, "a second live offboarding for Acme", ["o2", "Open", "eu", 30, 35, 7, "u1", Now, "acme"], "UNIQUE");
        Check(db, Ob, false, "the default tenant offboarded", ["o2", "Open", "us", 30, 35, 7, "u1", Now, "default"], "default tenant cannot be offboarded");
        Check(db, Ob, false, "an offboarding of a tenant that does not exist", ["o2", "Open", "us", 30, 35, 7, "u1", Now, "initech"], "existing tenant");
        Check(db, Ob, false, "a negative retention period", ["o2", "Open", "eu", -1, 35, 7, "u1", Now, "globex"], "CHECK");
        Check(db, Ob, false, "a recorded request that names no one", ["o2", "DeletionRequested", "eu", 30, 35, 7, "u1", Now, "globex"], "CHECK");
        Check(db, "UPDATE TenantOffboardings SET TenantId='globex' WHERE Id='o1'", false, "an offboarding moved to another tenant", null, TnMove);
        Check(db, "UPDATE TenantOffboardings SET Status='Deleted', DeletedAt='2026-10-21T00:00:00Z', BackupsExpireAt='2026-11-25T00:00:00Z', AuditRetainUntil='2033-10-21T00:00:00Z' WHERE Id='o1'", false, "a deletion with no recorded request", null, "needs a recorded request");
        Check(db, "UPDATE TenantOffboardings SET RetentionDays=0 WHERE Id='o1'", false, "the retention period shortened afterwards", null, "never change");
        Check(db, "UPDATE TenantOffboardings SET Status='DeletionRequested', DeletionRequestedAt=?, DeletionRequestedByUserId='u1', DeletionConfirmation='acme', DeleteNotBefore=?, Version=2 WHERE Id='o1'", true, "a deletion request recorded", ["2026-10-20T14:00:00Z", "2026-11-19T14:00:00Z"]);
        Check(db, "UPDATE TenantOffboardings SET DeleteNotBefore='2026-10-21T00:00:00Z' WHERE Id='o1'", false, "the earliest date of a recorded request moved earlier", null, "never change");
        const string Del = "UPDATE TenantOffboardings SET Status='Deleted', DeletedAt=?, BackupsExpireAt='2026-12-30T00:00:00Z', AuditRetainUntil='2033-11-19T00:00:00Z', Version=3 WHERE Id='o1'";
        Check(db, Del, false, "a deletion before the retention period has passed", ["2026-11-19T13:59:59Z"], "before its retention period");
        Exec(db, "INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES('h1','All','CASE-1','Litigation hold','op',?,'acme')", Now);
        Check(db, Del, false, "a deletion under a legal hold on everything", ["2026-11-19T14:00:00Z"], "legal hold applies");
        Exec(db, "UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op' WHERE Id='h1'", Now);
        Exec(db, "INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES('h2','Audit','CASE-2','Audit rows are evidence','op',?,'acme')", Now);
        Check(db, Del, true, "a deletion on the earliest date with only an audit hold in place", ["2026-11-19T14:00:00Z"]);
        Check(db, "UPDATE TenantOffboardings SET Status='Open' WHERE Id='o1'", false, "a deleted offboarding reopened", null, "deleted or canceled offboarding is final");
        Check(db, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-19T00:00:00Z' WHERE Id='o1'", false, "audit data purged while a legal hold applies", null, "under a legal hold is kept");
        Exec(db, "UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op' WHERE Id='h2'", Now);
        Check(db, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-18T23:59:59Z' WHERE Id='o1'", false, "audit data purged before its retention ends", null, "kept until its retention period ends");
        Check(db, "UPDATE TenantOffboardings SET AuditPurgedAt='2033-11-19T00:00:00Z' WHERE Id='o1'", true, "audit data purged once its retention has ended and no hold applies");
        Check(db, "UPDATE TenantOffboardings SET AuditPurgedAt='2034-01-01T00:00:00Z' WHERE Id='o1'", false, "the audit purge time changed afterwards", null, "recorded once");
        Check(db, "DELETE FROM TenantOffboardings WHERE Id='o1'", false, "an offboarding deleted", null, "kept for the record");

        const string Ck = "INSERT INTO OffboardingChecklistItems(Id,OffboardingId,ItemKey,TenantId) VALUES(?,?,?,?)";
        Check(db, Ck, true, "a checklist step", ["c1", "o1", "export-complete", "acme"]);
        Check(db, Ck, false, "the same step twice", ["c2", "o1", "export-complete", "acme"], "UNIQUE");
        Check(db, Ck, false, "a step with a key that is not on the checklist", ["c2", "o1", "wipe-disks", "acme"], "CHECK");
        Check(db, Ck, false, "a step stamped with another tenant than its offboarding", ["c2", "o1", "billing-settled", "globex"], "offboarding belongs to another tenant");
        Check(db, "UPDATE OffboardingChecklistItems SET TenantId='globex' WHERE Id='c1'", false, "a step moved to another tenant", null, TnMove);
        Check(db, "UPDATE OffboardingChecklistItems SET Status='Done', CompletedAt=?, Version=2 WHERE Id='c1'", true, "a step completed", [Now]);
        Check(db, "UPDATE OffboardingChecklistItems SET Status='Pending', CompletedAt=NULL WHERE Id='c1'", false, "a completed step taken back", null, "stays completed");
        Check(db, "UPDATE OffboardingChecklistItems SET ItemKey='billing-settled' WHERE Id='c1'", false, "a step turned into another step", null, "keeps its offboarding and its key");
        Check(db, "DELETE FROM OffboardingChecklistItems WHERE Id='c1'", false, "a step deleted", null, "kept for the record");

        const string Ex = "INSERT INTO TenantExports(Id,OffboardingId,Status,Region,RequestedByUserId,RequestedAt,TenantId) VALUES(?,?,?,?,?,?,?)";
        Check(db, Ex, true, "an export queued for the offboarding", ["x1", "o1", "Queued", "eu", "u1", Now, "acme"]);
        Check(db, Ex, true, "a standalone export", ["x2", null, "Queued", "eu", "u1", Now, "acme"]);
        Check(db, Ex, false, "an export stamped with another tenant than its offboarding", ["x3", "o1", "Queued", "eu", "u1", Now, "globex"], "offboarding belongs to another tenant");
        Check(db, "UPDATE TenantExports SET TenantId='globex' WHERE Id='x1'", false, "an export moved to another tenant", null, TnMove);
        Check(db, "UPDATE TenantExports SET Status='Done', CompletedAt=? WHERE Id='x1'", false, "an export done with no checksums", [Now], "CHECK");
        Check(db, $"UPDATE TenantExports SET Status='Done', ArchiveSha256='{h}', ManifestSha256='{h}', DataSha256='{h}', CompletedAt=?, ExpiresAt=? WHERE Id='x1'", true, "an export done with its checksums", [Now, "2026-11-20T14:00:00Z"]);
        Check(db, "UPDATE TenantExports SET DataSha256=? WHERE Id='x1'", false, "a completed export's data checksum changed", [new string('b', 64)], "keeps its checksums");
        Check(db, "UPDATE TenantExports SET VerifiedAt=?, VerifyOutcome='Import reproduced 4821 rows; data checksum matches', VerifiedByUserId='u1' WHERE Id='x1'", true, "a verification recorded", [Now]);
        Check(db, "UPDATE TenantExports SET VerifyOutcome='fine' WHERE Id='x1'", false, "a recorded verification edited", null, "recorded once");
        Check(db, "UPDATE TenantExports SET Status='Running' WHERE Id='x1'", false, "a completed export run again", null, "finished export is final");
        Check(db, "UPDATE TenantExports SET Status='Expired', ExpiredAt=?, StoragePath=NULL WHERE Id='x1'", true, "a completed export expires", [Now]);
        Check(db, "UPDATE TenantExports SET Status='Failed', Error='disk full' WHERE Id='x2'", true, "a queued export fails");
        Check(db, "UPDATE TenantExports SET Status='Queued' WHERE Id='x2'", false, "a failed export queued again", null, "finished export is final");
        Check(db, "UPDATE TenantExports SET Region='us' WHERE Id='x1'", false, "an export moved to another region", null, "keeps its offboarding, its requester and its region");
        Check(db, "DELETE FROM TenantExports WHERE Id='x1'", false, "an export deleted", null, "kept for the record");

        const string Lh = "INSERT INTO TenantLegalHolds(Id,Scope,Reference,Reason,PlacedByUserId,PlacedAt,TenantId) VALUES(?,?,?,?,?,?,?)";
        Check(db, Lh, true, "a legal hold on the audit data", ["h3", "Audit", "CASE-3", "Regulator inquiry", "op", Now, "acme"]);
        Check(db, Lh, false, "a hold with a scope that does not exist", ["h4", "Some", "CASE-4", "x", "op", Now, "acme"], "CHECK");
        Check(db, Lh, false, "a hold of a tenant that does not exist", ["h4", "All", "CASE-4", "x", "op", Now, "initech"], "existing tenant");
        Check(db, "UPDATE TenantLegalHolds SET TenantId='globex' WHERE Id='h3'", false, "a hold moved to another tenant", null, TnMove);
        Check(db, "UPDATE TenantLegalHolds SET Scope='All' WHERE Id='h3'", false, "a hold widened afterwards", null, "never change");
        Check(db, "UPDATE TenantLegalHolds SET Status='Released', ReleasedAt=?, ReleasedByUserId='op', Version=2 WHERE Id='h3'", true, "a hold released", [Now]);
        Check(db, "UPDATE TenantLegalHolds SET Status='Active', ReleasedAt=NULL WHERE Id='h3'", false, "a released hold brought back", null, "released legal hold is final");
        Check(db, "DELETE FROM TenantLegalHolds WHERE Id='h3'", false, "a hold deleted", null, "kept for the record");

        const string Cert = "INSERT INTO TenantDeletionCertificates(Id,OffboardingId,TenantSlug,TenantName,Region,DeletionRequestedAt,DeletionRequestedByUserId,DeleteNotBefore,DeletedAt,TablesPurged,RowsPurged,FilesPurged,RowsRetained,RetainedSummary,BackupsExpireAt,AuditRetainUntil,ContentSha256,IssuedAt,TenantId) "
            + "VALUES(?,?,'acme','Acme','eu','2026-10-20T14:00:00Z','u1','2026-11-19T14:00:00Z','2026-11-19T14:00:00Z',120,4821,12,310,'[]','2026-12-30T00:00:00Z','2033-11-19T00:00:00Z',?,?,?)";
        Check(db, Cert, true, "a certificate for the deleted offboarding", ["k1", "o1", h, "2026-11-19T14:05:00Z", "acme"]);
        Check(db, Cert, false, "a certificate of a tenant that does not exist", ["k2", "o1", h, "2026-11-19T14:05:00Z", "initech"], "existing tenant");
        Check(db, Cert, false, "a second certificate for the same offboarding", ["k2", "o1", h, "2026-11-19T14:05:00Z", "acme"], "UNIQUE");
        Check(db, Cert, false, "a certificate stamped with another tenant", ["k2", "o1", h, "2026-11-19T14:05:00Z", "globex"], "only for a deleted offboarding");
        Check(db, Cert, false, "a certificate dated before the retention period ended", ["k2", "o1", h, "2026-11-19T13:59:59Z", "acme"], "before the retention period ended");
        Check(db, "UPDATE TenantDeletionCertificates SET RowsPurged=1 WHERE Id='k1'", false, "a certificate edited", null, "never changes");
        Check(db, "UPDATE TenantDeletionCertificates SET TenantId='globex' WHERE Id='k1'", false, "a certificate moved to another tenant", null, TnMove);
        Check(db, "DELETE FROM TenantDeletionCertificates WHERE Id='k1'", false, "a certificate deleted", null, "kept for the record");
        AssertTrue(Count(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger' AND (name LIKE 'trg_Off_%' OR name LIKE 'trg_Tn_TenantOffboardings%' OR name LIKE 'trg_Tn_OffboardingChecklistItems%' OR name LIKE 'trg_Tn_TenantExports%' OR name LIKE 'trg_Tn_TenantLegalHolds%' OR name LIKE 'trg_Tn_TenantDeletionCertificates%')") == 34, "the offboarding tables carry 34 triggers");
    }
    // <<< UPGRADE 036 <<<
}
