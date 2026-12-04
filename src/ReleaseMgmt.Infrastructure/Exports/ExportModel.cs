using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Exports;

// The read model every export document renders from (REOS-50). Loaded once, in one read transaction, then rendered with no further database access,
// so a document is a consistent snapshot of the train at GeneratedAt. All times are UTC; the documents format them in Display:TimeZone through DisplayClock.

public sealed record TrainInfo(string Id, string Title, string Status, string RiskTier, DateOnly TargetDate, string? ChangeTicket, string? CloseCode, string? CloseNotes,
    DateTime? ActualStartAt, DateTime? ActualEndAt, int Version, DateTime CreatedAt, DateTime? RollbackRehearsedAt, string? RollbackRehearsedBy, ReleaseInfo? Release = null);

/// <summary>REOS-107: the release's key, owner, team, branch, on-call, type and target environments, as the documents print them (names, not ids).</summary>
public sealed record ReleaseInfo(string? Key, string? Owner, string? Team, string? Branch, string? OnCall, string? Type, IReadOnlyList<string> Environments, string? Workspace = null)
{
    /// <summary>One line of the parts that are set, e.g. <c>Workspace Payments · RLS-12 · Owner Rae Tran · Team Operations · Branch release/27.01 · On call SRE · Type CERT · Environments Staging, Production</c>; null when none is.</summary>
    public string? Line()
    {
        var parts = new List<string>();
        if (Workspace is not null) parts.Add($"Workspace {Workspace}");   // REOS-137 / D45: a document says which workspace it came from
        if (Key is not null) parts.Add(Key);
        if (Owner is not null) parts.Add($"Owner {Owner}");
        if (Team is not null) parts.Add($"Team {Team}");
        if (Branch is not null) parts.Add($"Branch {Branch}");
        if (OnCall is not null) parts.Add($"On call {OnCall}");
        if (Type is not null) parts.Add($"Type {Type}");
        if (Environments.Count > 0) parts.Add($"Environments {string.Join(", ", Environments)}");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}

public sealed record ChangeInfo(string? Justification, string? ImplementationPlan, string? RiskImpactAnalysis, string? BackoutPlan, string? TestPlan, string? CommunicationPlan, DateOnly? CabDate);
public sealed record WindowInfo(DateTime StartsAt, DateTime EndsAt);
public sealed record ProductRow(string Name, string Version, string ProjectCode);

public sealed record TaskRow(string Description, string? OwnerName, bool Done, DateTime? CompletedAt, string? CompletedByUserId, string? CompletedByName);
public sealed record GateRow(string Id, int Order, string Name, string Class, string Status, DateOnly DueOn, string? OwnerName, string? OwnerUserId, string? CertifiedByUserId, string? CertifiedByName,
    string? CertifiedByRole, DateTime? CertifiedAt, IReadOnlyList<TaskRow> Tasks, double? CycleHours);
public sealed record TransitionRow(DateTime At, string GateName, string From, string To, string? ActorName);
public sealed record WaiverRow(string GateName, string Reason, string RequestedBy, string? ApprovedBy, DateTime RequestedAt, DateTime? ApprovedAt);
public sealed record OverrideRow(string Ref, string WindowName, string Reason, string RequestedBy, string ApprovedBy, DateTime ApprovedAt, DateTime ExpiresAt);
public sealed record EscalationRow(string Detail, DateTime At);
public sealed record ConditionRow(string Text, string OwnerName, DateTime ExpiresAt, DateTime? ClosedAt, string? ClosedByName);
public sealed record DecisionRow(string Decision, string DecidedBy, string? DecidedByRole, DateTime DecidedAt, string? Notes, DateOnly? NewTarget, int GatesCertified, int GatesTotal,
    IReadOnlyList<(string Name, string Status)> GateStates, int OpenBlockersThen, string? WorstOpenSeverity, IReadOnlyList<ConditionRow> Conditions);
public sealed record BlockerRow(string Title, string Severity, string? ProductName, string? GateName, string? OwnerName, DateTime RaisedAt, DateTime? ResolvedAt);
public sealed record StepRow(string Id, string Code, string Section, string Title, string? Instructions, string? OwnerName, string? ProductName, DateTime PlannedStart, int PlannedMinutes, IReadOnlyList<string> DependsOn)
{
    public DateTime PlannedEnd => PlannedStart.AddMinutes(PlannedMinutes);
}
public sealed record ExecRow(string StepId, string Status, DateTime? ActualStart, DateTime? ActualEnd, string? ActorName, string? Note);
public sealed record RunRow(string Id, string Mode, DateTime StartedAt, DateTime? EndedAt, string? Outcome, string StartedBy, IReadOnlyDictionary<string, ExecRow> Executions);
public sealed record AttachmentRow(int No, string Id, string FileName, string ContentType, long SizeBytes, string Sha256, bool Locked, string EntityType, string EntityLabel, string UploaderName, DateTime UploadedAt);
public sealed record AuditLine(DateTime At, string? Actor, string Entity, string EntityId, string Action, string? Detail);
public sealed record CommRow(string Type, string Audience, string Channel, string Outcome, bool Rehearsal, string By, DateTime At);
public sealed record BaselineInfo(DateTime CapturedAt, DateOnly PlannedReleaseDate, IReadOnlyList<string> ProductNames);
public sealed record PirActionRow(string Text, string OwnerName, DateOnly DueOn, DateTime? DoneAt);
public sealed record PirInfo(string Status, string RequiredReason, DateTime? HeldAt, string? Summary, IReadOnlyList<PirActionRow> Actions);
public sealed record KnownIssueRow(string Title, string Severity, string Status, DateTime RaisedAt, DateTime? ResolvedAt, string? ExternalKey);
public sealed record MetricRow(string Key, string Title, string Label, double Value, string Unit, DateOnly? PeriodStart, DateOnly? PeriodEnd, DateTime CapturedAt);

/// <summary>REOS-181: one CAB decision on a change as the pack prints it (<c>Meeting</c> is the meeting's title, null when it was decided outside a meeting).</summary>
public sealed record CabPackDecision(string Decision, string By, DateTime At, string? Rationale, bool Retroactive, string? Meeting);
/// <summary>REOS-181: a change request linked to the train, with every decision on it. Read inside the same snapshot as the rest of the model.</summary>
public sealed record CabPackChange(string Id, string Key, string Title, string ChangeType, string Status, string Risk, string RequestedBy, DateTime CreatedAt, DateTime? SubmittedAt, DateTime? DecidedAt,
    DateTime? ImplementedAt, DateTime? ClosedAt, DateTime? PlannedStart, DateTime? PlannedEnd, string? RollbackNote, IReadOnlyList<CabPackDecision> Decisions);
/// <summary>REOS-181: a file the pack generates (one JSON per change request, <c>cab/CHG-0001.json</c>): its bytes and the SHA-256 of them, which the manifest and the PDF both print.</summary>
public sealed record CabPackFile(string Path, string ChangeKey, byte[] Bytes, string Sha256);
/// <summary>REOS-170: a file the pack generates for a GitHub release manifest (<c>github/acme-shop.csv</c>): its bytes and the SHA-256 of them, which manifest.csv and the PDF both print.</summary>
public sealed record GitHubPackFile(string Path, string Repository, byte[] Bytes, string Sha256);

public sealed record ExportModel(
    string JobId, string JobRef, string Kind, DateTime GeneratedAt, string GeneratedBy, DisplayClock Clock,
    TrainInfo Train, ChangeInfo Change, IReadOnlyList<string> Cis, WindowInfo? Window, IReadOnlyList<ProductRow> Products,
    IReadOnlyList<GateRow> Gates, IReadOnlyList<TransitionRow> Transitions, IReadOnlyList<WaiverRow> Waivers, IReadOnlyList<OverrideRow> Overrides, IReadOnlyList<EscalationRow> Escalations,
    IReadOnlyList<DecisionRow> Decisions, IReadOnlyList<BlockerRow> Blockers, IReadOnlyList<StepRow> Steps, IReadOnlyList<RunRow> Runs, IReadOnlyList<AttachmentRow> Attachments,
    IReadOnlyList<AuditLine> Audit, long AuditTotal, IReadOnlyList<CommRow> Comms, BaselineInfo? Baseline, PirInfo? Pir, IReadOnlyList<KnownIssueRow> KnownIssues)
{
    /// <summary>Rows written to MetricSnapshots for this job (evidence pack only); the document prints these, not a fresh query.</summary>
    public IReadOnlyList<MetricRow> Metrics { get; init; } = [];

    /// <summary>REOS-181 (D56): the change requests linked to the train and their CAB decisions, or null when the CAB module is off in the train's workspace (nothing about CAB is then in the pack, not even a heading).
    /// An empty list means the module is on and no change is linked.</summary>
    public IReadOnlyList<CabPackChange>? Cab { get; init; }

    /// <summary>REOS-181: the generated file of each change in <see cref="Cab"/>, in the same order; written into the ZIP and listed in manifest.csv with their SHA-256.</summary>
    public IReadOnlyList<CabPackFile> CabFiles { get; init; } = [];

    /// <summary>REOS-170 (D61): the newest GitHub release manifest of each repository linked to the train (the merged pull requests between two tags), or null when none was built (nothing about GitHub is then in the pack, not even a heading).</summary>
    public IReadOnlyList<ReleaseMgmt.Infrastructure.GitHub.GitHubManifestView>? GitHub { get; init; }

    /// <summary>REOS-170: the generated CSV of each manifest in <see cref="GitHub"/>, in the same order; written into the ZIP and listed in manifest.csv with their SHA-256.</summary>
    public IReadOnlyList<GitHubPackFile> GitHubFiles { get; init; } = [];

    /// <summary>The latest Live run: its executions are the "actuals" of the run sheet and the pack. Null before the train has gone live.</summary>
    /// <summary>The workspace name, or null for a model built without one.</summary>
    public string? WorkspaceName => Train.Release?.Workspace;

    /// <summary>The release key (RLS-284), or null when the train has none.</summary>
    public string? ReleaseKey => Train.Release?.Key;

    public RunRow? LiveRun => Runs.Where(r => r.Mode == "Live").OrderByDescending(r => r.StartedAt).FirstOrDefault();
}
