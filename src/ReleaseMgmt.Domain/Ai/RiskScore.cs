using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Ai;

/// <summary>
/// REOS-187 (D58): the explainable release risk score. The score is made by fixed rules over stored inputs and is the same every time for the same inputs; it is advisory (it never changes a status, blocks a move or approves anything).
/// AI only puts the finished score into words and never sets it. Everything here is pure: no database, no clock, no model. The thresholds are settings with defaults (<c>Ai:RiskScore:*</c>); the points of each rule and the level bands are fixed in
/// code and shown on screen, like the change-risk rules (REOS-176).
/// </summary>
public sealed record ReleaseRiskOptions
{
    public const string Section = "Ai:RiskScore";
    /// <summary>A freeze or chill window that starts or ends within this many hours of the deployment window counts as "near".</summary>
    public int NearFreezeHours { get; init; } = 48;
    /// <summary>A release that failed within this many days on a service this release also ships counts as a prior failure.</summary>
    public int PriorFailureLookbackDays { get; init; } = 90;
    /// <summary>Closed releases of the same risk tier needed before history counts. Below it the score uses the rules only and says so (cold start).</summary>
    public int MinHistory { get; init; } = 5;
    /// <summary>History adds 2 points at or above this failure rate (percent of closed releases of the tier that failed), 1 point at or above <see cref="HistoryMediumRatePercent"/>.</summary>
    public int HistoryHighRatePercent { get; init; } = 40;
    public int HistoryMediumRatePercent { get; init; } = 20;
}

/// <summary>A thing a factor is based on: a plain reference (type and id) the screen turns into a link, with the words that say what it is. A reference never carries a status.</summary>
public sealed record RiskEvidence(string Type, string Id, string Text);

public sealed record RiskBlockerInput(string Hop, string Guard, string Message);
public sealed record RiskGateInput(string Id, string Name, string State, DateOnly DueOn, DateOnly? BaselineDueOn);
/// <param name="State">Pending (requested, not yet decided) or Approved (the gate is waived).</param>
public sealed record RiskWaiverInput(string Id, string GateId, string GateName, string State);
public sealed record RiskFreezeInput(string Id, string Name, string Kind, DateTime StartsAt, DateTime EndsAt);
public sealed record RiskPriorFailureInput(string TrainId, string Title, string ServiceName, string Outcome, DateTime At);
public sealed record RiskChainInput(string AfterTrainId, string Message, int ShortByDays);
public sealed record RiskHistoryInput(string RiskTier, int Closed, int Failed);

/// <summary>Every stored value the rules read, in one record. The score is a function of this record and the options, nothing else, so it can be recomputed and checked later (<see cref="ReleaseRiskRules.Hash"/>).</summary>
public sealed record ReleaseRiskInput(string TrainId, string Title, string Status, string RiskTier, DateOnly Today, DateOnly Target, DateOnly? BaselineTarget, string NextHop,
    IReadOnlyList<RiskBlockerInput> Blockers, IReadOnlyList<RiskGateInput> Gates, IReadOnlyList<RiskWaiverInput> Waivers,
    DateTime? WindowStartsAt, DateTime? WindowEndsAt, IReadOnlyList<RiskFreezeInput> Freezes, bool RollbackRehearsed, DateTime? RollbackRehearsedAt,
    IReadOnlyList<RiskPriorFailureInput> PriorFailures, RiskChainInput? Chain, RiskHistoryInput History);

/// <param name="Points">What the rule added (0 when it did not apply); <paramref name="MaxPoints"/> is the most it can add. <paramref name="Why"/> says in words what was found, whether or not it applied. <paramref name="Source"/> names where the data comes from.</param>
public sealed record RiskFactorView(string Rule, string Label, bool Applied, int Points, int MaxPoints, string Why, string Source, IReadOnlyList<RiskEvidence> Evidence);

public sealed record ReleaseRiskAssessment(string RulesVersion, string Level, int Score, string LevelRule, IReadOnlyList<RiskFactorView> Factors, bool HistoryUsed, string HistoryNote);

/// <summary>One rule as the "how it was computed" panel lists it.</summary>
public sealed record ReleaseRiskRuleInfo(string Rule, string Label, int MaxPoints, string Points, string Description, string Source);

public sealed record ReleaseRiskRulesView(string RulesVersion, IReadOnlyList<ReleaseRiskRuleInfo> Rules, string LevelRule, ReleaseRiskOptions Thresholds);

public static class ReleaseRiskRules
{
    public const string RulesVersion = "risk-rules/1";
    public const string Advisory = "Advisory only: the score never blocks, approves or changes anything. People decide.";

    public const string Blockers = "Blockers", GateSlip = "GateSlip", OpenWaivers = "OpenWaivers", FreezeProximity = "FreezeProximity", RollbackNotRehearsed = "RollbackNotRehearsed",
        PriorFailures = "PriorFailures", VersionChain = "VersionChain", History = "History";

    public const string LevelRuleText = "Score 0 is Low, 1 to 2 Medium, 3 to 5 High, 6 or more Critical.";

    public static string LevelFor(int score) => score switch { <= 0 => ChangeRiskLevels.Low, <= 2 => ChangeRiskLevels.Medium, <= 5 => ChangeRiskLevels.High, _ => ChangeRiskLevels.Critical };

    public static ReleaseRiskRulesView Catalogue(ReleaseRiskOptions o) => new(RulesVersion,
    [
        new(Blockers, "Open readiness blockers", 3, "1 for 1 to 2, 2 for 3 to 5, 3 for 6 or more", "Items that still stop the release's next status move, from the same checks the Advance action runs.", "Readiness (the same guards as Advance)"),
        new(GateSlip, "Gates behind schedule", 3, "2 if two or more gates are late or one is more than 3 days late, else 1; plus 1 if a due date or the target moved later than the baseline", "Gates not yet Certified or Waived whose due date has passed, and due dates or the target date that moved later than the baseline captured at code freeze.", "Gate due dates, the baseline"),
        new(OpenWaivers, "Waivers in play", 3, "1 for each waiver request awaiting a decision and each gate waived, up to 3", "A waiver request not yet decided, or a gate that passed by waiver instead of certification: risk that is accepted rather than removed.", "Gate waivers"),
        new(FreezeProximity, "Freeze or chill window", 3, $"3 inside a freeze, 2 inside a chill, 1 within {o.NearFreezeHours} hours of one", "The deployment window overlaps, or lies close to, a freeze or chill window that covers one of the release's products. The worst one counts once.", "Freeze windows, the deployment window"),
        new(RollbackNotRehearsed, "Rollback not rehearsed", 2, "2 for High and Very high tiers, 1 for Moderate, 0 for Low", "No one has attested a rehearsed rollback. The need grows with the release's risk tier.", "The rollback attestation, the risk tier"),
        new(PriorFailures, "Prior failure on the same service", 2, "2", $"A release that closed Unsuccessful or was aborted in the last {o.PriorFailureLookbackDays} days shipped a service this release also ships.", "Closed releases, the service catalog"),
        new(VersionChain, "Version chain too tight", 2, "1 if the date comes 1 to 2 days too soon after the release before it, 2 if 3 or more", "A later release of a version is planned too soon after the one before it in the chain.", "The version chain"),
        new(History, "History of similar releases", 2, $"2 if {o.HistoryHighRatePercent}% or more of closed releases of the same risk tier failed, 1 if {o.HistoryMediumRatePercent}% or more", $"Needs at least {o.MinHistory} closed releases of the same risk tier. With fewer, this rule adds nothing and the score is rules only.", "Closed releases of the same risk tier (plan, actuals, close codes)"),
    ], LevelRuleText, o);

    private static string Utc(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string N(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
    private static string Join(IEnumerable<string> names) { var l = names.ToList(); return l.Count <= 3 ? string.Join(", ", l) : string.Join(", ", l.Take(3)) + $" and {l.Count - 3} more"; }

    /// <summary>All eight rules, always in this order, each with what it found. The level comes only from the points that were added, so the list always explains the level.</summary>
    public static ReleaseRiskAssessment Assess(ReleaseRiskInput i, ReleaseRiskOptions o)
    {
        var factors = new List<RiskFactorView>
        {
            BlockersFactor(i), GateSlipFactor(i), WaiversFactor(i), FreezeFactor(i, o), RollbackFactor(i), PriorFailureFactor(i), ChainFactor(i), HistoryFactor(i, o),
        };
        var score = factors.Sum(f => f.Points);
        var hist = factors[^1];
        var used = hist.Rule == History && i.History.Closed >= o.MinHistory;
        return new(RulesVersion, LevelFor(score), score, LevelRuleText, factors, used,
            used ? $"History counted: {N(i.History.Closed, "closed release", "closed releases")} of the {TierWords(i.RiskTier)} tier."
                 : $"Cold start: only {N(i.History.Closed, "closed release", "closed releases")} of the {TierWords(i.RiskTier)} tier (at least {o.MinHistory} needed), so this score uses the rules only.");
    }

    public static string TierWords(string tier) => tier switch { "VeryHigh" => "Very high", _ => tier };

    private static RiskFactorView Make(string rule, string label, int max, int points, string why, string source, IReadOnlyList<RiskEvidence>? evidence = null) =>
        new(rule, label, points > 0, points, max, why, source, evidence ?? []);

    private static RiskFactorView BlockersFactor(ReleaseRiskInput i)
    {
        const string source = "Readiness: the same checks the Advance action runs";
        var n = i.Blockers.Count;
        if (n == 0) return Make(Blockers, "Open readiness blockers", 3, 0, $"Nothing stops the move to {i.NextHop}.", source);
        var pts = n <= 2 ? 1 : n <= 5 ? 2 : 3;
        var ev = i.Blockers.Take(10).Select(b => new RiskEvidence("Train", i.TrainId, b.Message)).ToList();
        return Make(Blockers, "Open readiness blockers", 3, pts, $"{N(n, "item still stops", "items still stop")} the move to {i.NextHop}: {Join(i.Blockers.Select(b => b.Message))}.", source, ev);
    }

    private static RiskFactorView GateSlipFactor(ReleaseRiskInput i)
    {
        const string source = "Gate due dates and the baseline captured at code freeze";
        var late = i.Gates.Where(g => g.State is "Pending" or "InProgress" or "Failed" && g.DueOn < i.Today).OrderBy(g => g.DueOn).ToList();
        var moved = i.Gates.Where(g => g.BaselineDueOn is { } b && g.DueOn > b).ToList();
        var targetMoved = i.BaselineTarget is { } bt && i.Target > bt;
        if (late.Count == 0 && moved.Count == 0 && !targetMoved)
            return Make(GateSlip, "Gates behind schedule", 3, 0, i.BaselineTarget is null ? "No gate is past its due date. No baseline has been captured yet, so moved dates cannot be compared." : "No gate is past its due date and no date moved later than the baseline.", source);
        var pts = 0;
        var parts = new List<string>();
        var evidence = new List<RiskEvidence>();
        if (late.Count > 0)
        {
            var maxLate = late.Max(g => i.Today.DayNumber - g.DueOn.DayNumber);
            pts += late.Count >= 2 || maxLate > 3 ? 2 : 1;
            parts.Add($"{N(late.Count, "gate is", "gates are")} past due ({Join(late.Select(g => $"{g.Name}, due {Day(g.DueOn)}"))}; the latest by {N(maxLate, "day", "days")})");
            evidence.AddRange(late.Select(g => new RiskEvidence("Gate", g.Id, $"{g.Name} was due {Day(g.DueOn)} and is {g.State}")));
        }
        if (moved.Count > 0 || targetMoved)
        {
            pts += 1;
            var bits = new List<string>();
            if (moved.Count > 0) { bits.Add($"{N(moved.Count, "gate due date", "gate due dates")} moved later ({Join(moved.Select(g => $"{g.Name}, {Day(g.BaselineDueOn!.Value)} to {Day(g.DueOn)}"))})"); evidence.AddRange(moved.Select(g => new RiskEvidence("Gate", g.Id, $"{g.Name} moved from {Day(g.BaselineDueOn!.Value)} to {Day(g.DueOn)}"))); }
            if (targetMoved) { bits.Add($"the target date moved from {Day(i.BaselineTarget!.Value)} to {Day(i.Target)}"); evidence.Add(new RiskEvidence("Train", i.TrainId, $"Target moved from {Day(i.BaselineTarget!.Value)} to {Day(i.Target)}")); }
            parts.Add("compared with the baseline, " + string.Join(" and ", bits));
        }
        pts = Math.Min(3, pts);
        return Make(GateSlip, "Gates behind schedule", 3, pts, char.ToUpperInvariant(parts[0][0]) + parts[0][1..] + (parts.Count > 1 ? "; " + parts[1] : "") + ".", source, evidence);
    }

    private static RiskFactorView WaiversFactor(ReleaseRiskInput i)
    {
        const string source = "Gate waiver requests and waived gates";
        var pending = i.Waivers.Where(w => w.State == "Pending").ToList();
        var approved = i.Waivers.Where(w => w.State == "Approved").ToList();
        var n = pending.Count + approved.Count;
        if (n == 0) return Make(OpenWaivers, "Waivers in play", 3, 0, "No waiver is requested and no gate passed by waiver.", source);
        var parts = new List<string>();
        if (pending.Count > 0) parts.Add($"{N(pending.Count, "waiver request awaits", "waiver requests await")} a decision ({Join(pending.Select(w => w.GateName))})");
        if (approved.Count > 0) parts.Add($"{N(approved.Count, "gate passed", "gates passed")} by waiver ({Join(approved.Select(w => w.GateName))})");
        var ev = i.Waivers.Select(w => new RiskEvidence("Gate", w.GateId, w.State == "Pending" ? $"Waiver requested for {w.GateName}" : $"{w.GateName} was waived")).ToList();
        return Make(OpenWaivers, "Waivers in play", 3, Math.Min(3, n), string.Join("; ", parts) + ".", source, ev);
    }

    private static RiskFactorView FreezeFactor(ReleaseRiskInput i, ReleaseRiskOptions o)
    {
        const string source = "Freeze windows and the release's deployment window";
        if (i.WindowStartsAt is not { } s || i.WindowEndsAt is not { } e)
            return Make(FreezeProximity, "Freeze or chill window", 3, 0, "The release has no deployment window yet, so freeze proximity cannot be judged.", source);
        var near = TimeSpan.FromHours(o.NearFreezeHours);
        RiskFreezeInput? best = null; var bestPts = 0;
        foreach (var f in i.Freezes)
        {
            var inside = f.StartsAt < e && f.EndsAt > s;
            var close = f.StartsAt < e + near && f.EndsAt > s - near;
            var pts = inside ? (f.Kind == "Freeze" ? ChangeRiskRules.InsideFreezePoints : ChangeRiskRules.InsideChillPoints) : close ? ChangeRiskRules.NearWindowPoints : 0;
            if (pts > bestPts) { best = f; bestPts = pts; }
        }
        if (best is null) return Make(FreezeProximity, "Freeze or chill window", 3, 0, $"No freeze or chill window that covers the release's products overlaps the deployment window ({Utc(s)} to {Utc(e)}) or lies within {o.NearFreezeHours} hours of it.", source);
        var where = bestPts >= ChangeRiskRules.InsideChillPoints ? "overlaps" : $"lies within {o.NearFreezeHours} hours of";
        return Make(FreezeProximity, "Freeze or chill window", 3, bestPts, $"The deployment window ({Utc(s)} to {Utc(e)}) {where} the {best.Kind.ToLowerInvariant()} window \"{best.Name}\" ({Utc(best.StartsAt)} to {Utc(best.EndsAt)}).", source,
            [new RiskEvidence("FreezeWindow", best.Id, $"{best.Name}: {best.Kind} {Utc(best.StartsAt)} to {Utc(best.EndsAt)}")]);
    }

    private static RiskFactorView RollbackFactor(ReleaseRiskInput i)
    {
        const string source = "The rollback attestation and the risk tier";
        if (i.RollbackRehearsed) return Make(RollbackNotRehearsed, "Rollback not rehearsed", 2, 0, i.RollbackRehearsedAt is { } at ? $"A rehearsed rollback was attested on {Utc(at)}." : "A rehearsed rollback is attested.", source);
        var pts = i.RiskTier switch { "High" or "VeryHigh" => 2, "Moderate" => 1, _ => 0 };
        var why = pts == 0 ? $"No rollback rehearsal is attested, which the {TierWords(i.RiskTier)} tier does not need."
            : $"No rollback rehearsal is attested for a release of the {TierWords(i.RiskTier)} tier.";
        return Make(RollbackNotRehearsed, "Rollback not rehearsed", 2, pts, why, source, pts > 0 ? [new RiskEvidence("Train", i.TrainId, "Rollback attestation")] : null);
    }

    private static RiskFactorView PriorFailureFactor(ReleaseRiskInput i)
    {
        const string source = "Closed releases and the service catalog";
        if (i.PriorFailures.Count == 0) return Make(PriorFailures, "Prior failure on the same service", 2, 0, "No recent release that failed shipped a service this release also ships.", source);
        var ev = i.PriorFailures.Select(p => new RiskEvidence("Train", p.TrainId, $"{p.Title}: {p.Outcome} on {Day(DateOnly.FromDateTime(p.At))}, ships {p.ServiceName}")).ToList();
        return Make(PriorFailures, "Prior failure on the same service", 2, 2, $"{N(i.PriorFailures.Count, "release", "releases")} that failed shipped a service this one ships: {Join(i.PriorFailures.Select(p => $"{p.Title} ({p.Outcome.ToLowerInvariant()}, {p.ServiceName})"))}.", source, ev);
    }

    private static RiskFactorView ChainFactor(ReleaseRiskInput i)
    {
        const string source = "The version chain";
        if (i.Chain is not { } c) return Make(VersionChain, "Version chain too tight", 2, 0, "The release is not too close behind an earlier release of its version, or is not part of a version.", source);
        var pts = c.ShortByDays >= 3 ? 2 : 1;
        return Make(VersionChain, "Version chain too tight", 2, pts, c.Message + ".", source, [new RiskEvidence("Train", c.AfterTrainId, "The release before it in the version chain")]);
    }

    private static RiskFactorView HistoryFactor(ReleaseRiskInput i, ReleaseRiskOptions o)
    {
        const string source = "Closed releases of the same risk tier";
        var h = i.History;
        if (h.Closed < o.MinHistory)
            return Make(History, "History of similar releases", 2, 0, $"Cold start: {N(h.Closed, "closed release", "closed releases")} of the {TierWords(i.RiskTier)} tier so far; at least {o.MinHistory} are needed before history counts. The score uses the rules only.", source);
        var rate = h.Failed * 100.0 / h.Closed;
        var pts = rate >= o.HistoryHighRatePercent ? 2 : rate >= o.HistoryMediumRatePercent ? 1 : 0;
        var why = $"{h.Failed} of {h.Closed} closed releases of the {TierWords(i.RiskTier)} tier failed ({rate.ToString("0", CultureInfo.InvariantCulture)}%; closed Unsuccessful or aborted).";
        return Make(History, "History of similar releases", 2, pts, why, source);
    }

    // ---- reproducibility -------------------------------------------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Canonical = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    /// <summary>The stored inputs as one canonical text. The same input always gives the same text.</summary>
    public static string Canonicalise(ReleaseRiskInput input) => JsonSerializer.Serialize(input, Canonical);

    /// <summary>SHA-256 of the canonical inputs together with the rules version and the thresholds: the same value means the same score.</summary>
    public static string Hash(ReleaseRiskInput input, ReleaseRiskOptions o) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RulesVersion + "|" + JsonSerializer.Serialize(o, Canonical) + "|" + Canonicalise(input))));
}

/// <summary>The score of one release as the screens and the explainer read it. <c>Scored</c> is false for a release that is no longer open (Complete or Aborted): there is nothing left to advise on.</summary>
public sealed record ReleaseRiskView(string TrainId, string Title, string Status, bool Scored, string? Level, int? Score, string LevelRule, string RulesVersion, DateTime AsOf, string InputHash,
    IReadOnlyList<RiskFactorView> Factors, string HistoryNote, string Advisory, string? Message = null)
{
    /// <summary>The workspace the release belongs to. Not sent to clients: the AI retrieval checks it again.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string WorkspaceId { get; init; } = "";
}

/// <summary>For people who may audit (Governance Officers, RTEs, Release Managers): the exact inputs the score was computed from and the rules, so the score can be checked by hand.</summary>
public sealed record ReleaseRiskComputation(ReleaseRiskView Risk, ReleaseRiskInput Inputs, string CanonicalInputs, ReleaseRiskRulesView Rules);

public static class RiskGuards
{
    public const string RiskNotScored = "RiskNotScored";   // the release is Complete or Aborted: it is no longer scored
}

public interface IReleaseRisk
{
    /// <summary>Null result NotFound for an unknown release. Reads only; writes nothing.</summary>
    Task<ServiceResult<ReleaseRiskView>> GetAsync(string trainId, CancellationToken ct = default);
    Task<ServiceResult<ReleaseRiskComputation>> ComputationAsync(string trainId, CancellationToken ct = default);
    /// <summary>Records the score as it stood (an audit row 'RiskScore' / 'Scored' with the level, the score, the rules version and the input hash), so the accuracy report can later compare it with the outcome. The action id is the AI explanation it was asked for with, if any.</summary>
    Task RecordSnapshotAsync(ReleaseRiskView view, string? aiActionId, Actor actor, CancellationToken ct = default);
    Task<RiskAccuracyReport> AccuracyAsync(CancellationToken ct = default);
}

// ---- the explanation must match the factor list -----------------------------------------------------------------------------------------

public static class RiskExplanationCheck
{
    private static readonly Regex LevelBefore = new(@"\b(low|medium|high|critical)\s+risk\b(?!\s+tier)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LevelAfter = new(@"\brisk(?:\s+level)?\s*(?:is|of|:|=)\s*(?:now\s+)?(low|medium|high|critical)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScoreNumber = new(@"\bscore\s*(?:of|is|:|=)?\s*(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The explanation may put the score in words but may not contradict it. It is withheld when it names a risk level other than the computed one or a different score number. This catches a model that
    /// "re-scores"; the factor list beside it is always the authority (the screen shows the list whatever the words say). Returns null when the words agree, else the reason.
    /// </summary>
    public static string? Contradiction(string? text, string level, int score)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (Match m in LevelBefore.Matches(text)) if (!m.Groups[1].Value.Equals(level, StringComparison.OrdinalIgnoreCase)) return $"The wording says {m.Groups[1].Value.ToLowerInvariant()} risk, but the computed level is {level}";
        foreach (Match m in LevelAfter.Matches(text)) if (!m.Groups[1].Value.Equals(level, StringComparison.OrdinalIgnoreCase)) return $"The wording says the risk is {m.Groups[1].Value.ToLowerInvariant()}, but the computed level is {level}";
        foreach (Match m in ScoreNumber.Matches(text)) if (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) != score) return $"The wording says a score of {m.Groups[1].Value}, but the computed score is {score}";
        return null;
    }
}

public static class RiskPrompts
{
    public const string Version = "risk-score/1";

    public const string System =
        "You explain a release risk score to a release manager in plain language. The level and the score were computed by fixed rules and are final: you cannot change, recompute or second-guess them, and you must never state a different level or score. " +
        "Use only the factors given. Mention each factor that added points, in order of its points, say what it means for the release in one sentence, and say what a person could do about it. Do not invent factors, dates or names. " +
        "If history was not used because there is too little, say the score uses the rules only. You are advisory: do not say the release is approved, blocked or cleared. Write 3 to 6 short sentences of plain text.";

    public const string Instruction = "Explain the release risk score using the computed level, the score and the factor list.";
}

// ---- accuracy against outcomes ----------------------------------------------------------------------------------------------------------

public sealed record RiskSnapshotPoint(string TrainId, DateTime At, string Level, int Score, string RulesVersion);
/// <param name="Outcome">Successful, SuccessfulWithIssues, Unsuccessful or Aborted.</param>
public sealed record RiskOutcome(string TrainId, string Title, DateTime ClosedAt, string Outcome);
public sealed record RiskAccuracyBand(string Level, int Releases, int Failed, int WithIssues, double? FailureRatePercent);
public sealed record RiskAccuracyRow(string TrainId, string Title, string Level, int Score, DateTime ScoredAt, string Outcome, bool Failed);
public sealed record RiskAccuracyReport(DateTime AsOf, int ClosedReleases, int Tracked, IReadOnlyList<RiskAccuracyBand> Bands, string Summary, string Method, IReadOnlyList<RiskAccuracyRow> Rows);

public static class RiskAccuracy
{
    public const string Method = "For each release that has closed (Complete or Aborted) and had a score recorded before it closed, the last recorded score is compared with what happened. A release counts as failed when it closed Unsuccessful or was aborted; " +
        "Successful with issues is counted separately. A score is recorded when someone asks for the AI explanation of it. Releases scored only on screen, without that request, are not tracked.";

    public static RiskAccuracyReport Build(IEnumerable<RiskSnapshotPoint> snapshots, IEnumerable<RiskOutcome> outcomes, DateTime asOf)
    {
        var closed = outcomes.ToList();
        var byTrain = snapshots.GroupBy(s => s.TrainId).ToDictionary(g => g.Key, g => g.OrderBy(s => s.At).ToList());
        var rows = new List<RiskAccuracyRow>();
        foreach (var o in closed.OrderBy(c => c.ClosedAt))
        {
            if (!byTrain.TryGetValue(o.TrainId, out var list)) continue;
            var last = list.LastOrDefault(s => s.At <= o.ClosedAt);
            if (last is null) continue;
            rows.Add(new(o.TrainId, o.Title, last.Level, last.Score, last.At, o.Outcome, o.Outcome is "Unsuccessful" or "Aborted"));
        }
        var bands = ChangeRiskLevels.All.Select(l =>
        {
            var r = rows.Where(x => x.Level == l).ToList();
            return new RiskAccuracyBand(l, r.Count, r.Count(x => x.Failed), r.Count(x => x.Outcome == "SuccessfulWithIssues"), r.Count == 0 ? null : Math.Round(r.Count(x => x.Failed) * 100.0 / r.Count, 1));
        }).ToList();
        return new(asOf, closed.Count, rows.Count, bands, Summarise(closed.Count, rows.Count, bands), Method, rows);
    }

    private static string Summarise(int closed, int tracked, IReadOnlyList<RiskAccuracyBand> bands)
    {
        if (closed == 0) return "No release has closed yet, so there is nothing to compare the scores with.";
        if (tracked == 0) return $"{closed} closed {(closed == 1 ? "release has" : "releases have")} no recorded score: a score is recorded when someone asks for its AI explanation. Nothing can be compared yet.";
        var withData = bands.Where(b => b.FailureRatePercent is not null).ToList();
        var line = string.Join("; ", withData.Select(b => $"{b.Level}: {b.Failed} of {b.Releases} failed ({b.FailureRatePercent!.Value.ToString("0.#", CultureInfo.InvariantCulture)}%)"));
        var ordered = withData.Count >= 2 && withData.Zip(withData.Skip(1)).All(p => p.First.FailureRatePercent <= p.Second.FailureRatePercent);
        var verdict = withData.Count < 2 ? "Too few levels have data to say whether higher levels fail more often." : ordered ? "Higher levels failed at least as often as lower ones so far." : "Higher levels have not yet failed more often than lower ones: the rules may need tuning.";
        return $"{tracked} of {closed} closed releases had a recorded score. {line}. {verdict}";
    }
}
