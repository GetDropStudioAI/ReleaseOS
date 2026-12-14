using System.Data.Common;

namespace ReleaseMgmt.Infrastructure.Offboarding;

/// <summary>How a table belongs to a tenant. Direct: it has a TenantId. Child: it has none and belongs to the tenant of its parent row. Tenant: the tenant's own row. Chain: AuditChainHeads (ChainId is a workspace id).</summary>
public sealed record TableRef(string Name, string Kind, string? Column = null, string? Parent = null);

/// <summary>
/// REOS-205: which rows of which tables are "the tenant's data", for the export, the clean-instance import check and the deletion. It is the same classification as the row-level-security generator
/// (<c>tools/gen_pg_schema.py</c>, CHILD_PARENT) and a test keeps the two equal. A table that fits none of the kinds stops the caller (never defaulted silently, CLAUDE.md): a new table must be classified here.
/// </summary>
public static class TenantDataMap
{
    /// <summary>A child table: its column naming the parent row, and the parent table (whose Id it holds). Equal to CHILD_PARENT in tools/gen_pg_schema.py.</summary>
    public static readonly IReadOnlyDictionary<string, (string Column, string Parent)> Children = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["TeamMembers"] = ("TeamId", "Teams"), ["UserSessionState"] = ("UserId", "Users"), ["SessionRevocations"] = ("UserId", "Users"),
        ["TemplateGates"] = ("TemplateId", "TrainTemplates"), ["TemplateSteps"] = ("TemplateId", "TrainTemplates"), ["TemplateTasks"] = ("TemplateId", "TrainTemplates"),
        ["TemplateMilestones"] = ("TemplateId", "TrainTemplates"), ["TemplateCommSchedule"] = ("TemplateId", "TrainTemplates"),
        ["ChangeRecords"] = ("ReleaseTrainId", "ReleaseTrains"), ["AffectedCIs"] = ("ReleaseTrainId", "ReleaseTrains"), ["DeploymentWindows"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["BundledProducts"] = ("ReleaseTrainId", "ReleaseTrains"), ["StageGates"] = ("ReleaseTrainId", "ReleaseTrains"), ["Attachments"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["RunbookSteps"] = ("ReleaseTrainId", "ReleaseTrains"), ["RunbookRuns"] = ("ReleaseTrainId", "ReleaseTrains"), ["Blockers"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["KnownIssues"] = ("ReleaseTrainId", "ReleaseTrains"), ["GoNoGoDecisions"] = ("ReleaseTrainId", "ReleaseTrains"), ["PostImplementationReviews"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["FreezeOverrides"] = ("ReleaseTrainId", "ReleaseTrains"), ["Baselines"] = ("ReleaseTrainId", "ReleaseTrains"), ["ExternalLinks"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["CommTemplates"] = ("ReleaseTrainId", "ReleaseTrains"), ["CommSchedule"] = ("ReleaseTrainId", "ReleaseTrains"), ["ParsePreviews"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["TrainMilestones"] = ("ReleaseTrainId", "ReleaseTrains"), ["TrainEnvironments"] = ("ReleaseTrainId", "ReleaseTrains"),
        ["MilestoneDependencies"] = ("MilestoneId", "TrainMilestones"), ["MetricSnapshots"] = ("ExportJobId", "ExportJobs"),
        ["DeploymentEvents"] = ("DeploymentId", "Deployments"), ["ApprovalPolicyRequirements"] = ("PolicyId", "ApprovalPolicies"), ["ApprovalDecisions"] = ("ApprovalId", "Approvals"),
        ["GateTransitions"] = ("StageGateId", "StageGates"), ["GateWaivers"] = ("StageGateId", "StageGates"), ["ChecklistTasks"] = ("StageGateId", "StageGates"),
        ["StepDependencies"] = ("StepId", "RunbookSteps"), ["StepExecutions"] = ("RunId", "RunbookRuns"), ["GoNoGoConditions"] = ("DecisionId", "GoNoGoDecisions"),
        ["PirActions"] = ("PirId", "PostImplementationReviews"), ["CommDispatches"] = ("CommTemplateId", "CommTemplates"),
        ["CabAgendaItems"] = ("MeetingId", "CabMeetings"), ["CabAttendees"] = ("MeetingId", "CabMeetings"), ["CabDecisions"] = ("ChangeRequestId", "ChangeRequests"),
    };

    /// <summary>The record of the offboarding itself, the audit log and the tenant's own row. A deletion keeps these (audit data is kept for the retention policy; the five record tables are the proof); an export includes the audit data and the tenant row.</summary>
    public static readonly IReadOnlySet<string> Retained = new HashSet<string>(StringComparer.Ordinal)
    {
        "Tenants", "AuditEvents", "AuditChainHeads", "TenantOffboardings", "OffboardingChecklistItems", "TenantExports", "TenantLegalHolds", "TenantDeletionCertificates",
    };

    /// <summary>Tables an export leaves out, and why: credential material a customer must not be handed and could not use (token hashes, wrapped keys), session state, and the queue's own internals. The reasons go in the manifest.</summary>
    public static readonly IReadOnlyDictionary<string, string> NotExported = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ApiTokens"] = "credential: token hashes are never handed out", ["IngestKeys"] = "credential: key hashes are never handed out", ["IcsTokens"] = "credential: calendar feed secrets are never handed out",
        ["ScimTokens"] = "credential: token hashes are never handed out", ["TenantKeys"] = "credential: wrapped data keys stay in the key store", ["SsoAssertionReplays"] = "security state: replay cache",
        ["IdempotencyKeys"] = "operational state: replay cache for API calls", ["SessionRevocations"] = "session state", ["UserSessionState"] = "session state",
        ["Jobs"] = "queue internals", ["JobSchedules"] = "queue internals",
        ["TenantOffboardings"] = "the offboarding record itself", ["OffboardingChecklistItems"] = "the offboarding record itself", ["TenantExports"] = "the offboarding record itself",
        ["TenantLegalHolds"] = "kept by the operator, not the tenant's data", ["TenantDeletionCertificates"] = "the offboarding record itself",
    };

    /// <summary>Every table of the connected database, classified. Throws for a table that fits no kind.</summary>
    public static async Task<IReadOnlyDictionary<string, TableRef>> ClassifyAsync(DbConnection c, DbTransaction? tx, CancellationToken ct)
    {
        var names = new List<string>();
        await using (var cmd = Command(c, tx, "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite!_%' ESCAPE '!' AND name NOT LIKE '!_!_EF%' ESCAPE '!' ORDER BY name"))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        var map = new Dictionary<string, TableRef>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var t in names)
        {
            if (t == "Tenants") { map[t] = new(t, "Tenant"); continue; }
            if (t == "AuditChainHeads") { map[t] = new(t, "Chain", "ChainId", "Workspaces"); continue; }
            if (await HasColumnAsync(c, tx, t, "TenantId", ct)) { map[t] = new(t, "Direct"); continue; }
            if (Children.TryGetValue(t, out var p)) { map[t] = new(t, "Child", p.Column, p.Parent); continue; }
            problems.Add(t);
        }
        if (problems.Count > 0) throw new InvalidOperationException($"{string.Join(", ", problems)} fit no kind in TenantDataMap (no TenantId, not a child): classify them (TenantDataMap.Children and tools/gen_pg_schema.py CHILD_PARENT) before a tenant can be exported or deleted");
        return map;
    }

    /// <summary>A WHERE condition (no WHERE keyword) true for the tenant's rows of <paramref name="table"/>; the tenant id is the parameter <c>@t</c>. Unqualified column names, so it nests inside a subquery.</summary>
    public static string Predicate(IReadOnlyDictionary<string, TableRef> map, string table)
    {
        var t = map[table];
        return t.Kind switch
        {
            "Tenant" => "\"Id\" = @t",
            "Direct" => "\"TenantId\" = @t",
            "Chain" => "\"ChainId\" IN (SELECT \"Id\" FROM \"Workspaces\" WHERE \"TenantId\" = @t)",
            _ => $"\"{t.Column}\" IN (SELECT \"Id\" FROM \"{t.Parent}\" WHERE {Predicate(map, t.Parent!)})",
        };
    }

    /// <summary>The tables ordered so a table comes after the tables its foreign keys point at (parents first). A cycle is broken by name; callers defer foreign-key checks to the end of the transaction.</summary>
    public static async Task<List<string>> ParentsFirstAsync(DbConnection c, DbTransaction? tx, IEnumerable<string> tables, CancellationToken ct)
    {
        var set = new HashSet<string>(tables, StringComparer.Ordinal);
        var deps = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var t in set)
        {
            var d = new HashSet<string>(StringComparer.Ordinal);
            await using var cmd = Command(c, tx, $"PRAGMA foreign_key_list(\"{t}\")");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { var parent = r.GetString(2); if (parent != t && set.Contains(parent)) d.Add(parent); }
            deps[t] = d;
        }
        var ordered = new List<string>(); var remaining = set.OrderBy(x => x, StringComparer.Ordinal).ToList();
        while (remaining.Count > 0)
        {
            var ready = remaining.Where(t => deps[t].All(ordered.Contains)).ToList();
            if (ready.Count == 0) ready = [remaining[0]];   // a cycle: take the first by name
            foreach (var t in ready) { ordered.Add(t); remaining.Remove(t); }
        }
        return ordered;
    }

    public static async Task<List<string>> ColumnsAsync(DbConnection c, DbTransaction? tx, string table, CancellationToken ct)
    {
        var cols = new List<string>();
        await using var cmd = Command(c, tx, $"PRAGMA table_info(\"{table}\")");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) cols.Add(r.GetString(1));
        return cols;
    }

    private static async Task<bool> HasColumnAsync(DbConnection c, DbTransaction? tx, string table, string column, CancellationToken ct) => (await ColumnsAsync(c, tx, table, ct)).Contains(column);

    public static DbCommand Command(DbConnection c, DbTransaction? tx, string sql, params (string Name, object? Value)[] p)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.Transaction = tx;
        foreach (var (n, v) in p) { var prm = cmd.CreateParameter(); prm.ParameterName = n; prm.Value = v ?? DBNull.Value; cmd.Parameters.Add(prm); }
        return cmd;
    }
}

/// <summary>
/// Suspends and restores a database's rules (its triggers) for ONE transaction: SQLite runs DDL inside a transaction, so the drop and the re-create commit or roll back together with the work between them, and no other
/// connection ever sees the rules missing. Used only for the tenant purge (the keep-the-record triggers exist to refuse exactly what a deletion does; the service has already checked the retention period and the legal
/// holds, and the trigger on the offboarding row re-checks them when the work is recorded, in the same transaction) and for the import into a clean instance (the rows are already valid and must not fire cascades).
/// The triggers come back verbatim and in their original order (the order decides which rule's message a caller sees); a test asserts the set and order are unchanged.
/// </summary>
public static class RuleSuspension
{
    public static async Task<IReadOnlyList<(string Name, string Sql)>> SuspendAsync(DbConnection c, DbTransaction tx, CancellationToken ct)
    {
        var triggers = new List<(string, string)>();
        await using (var cmd = TenantDataMap.Command(c, tx, "SELECT name, sql FROM sqlite_master WHERE type='trigger' ORDER BY rowid"))
        await using (var r = await cmd.ExecuteReaderAsync(ct)) while (await r.ReadAsync(ct)) triggers.Add((r.GetString(0), r.GetString(1)));
        foreach (var (name, _) in triggers) await using (var drop = TenantDataMap.Command(c, tx, $"DROP TRIGGER \"{name}\"")) await drop.ExecuteNonQueryAsync(ct);
        return triggers;
    }

    public static async Task RestoreAsync(DbConnection c, DbTransaction tx, IReadOnlyList<(string Name, string Sql)> triggers, CancellationToken ct)
    {
        foreach (var (_, sql) in triggers) await using (var create = TenantDataMap.Command(c, tx, sql)) await create.ExecuteNonQueryAsync(ct);
    }
}
