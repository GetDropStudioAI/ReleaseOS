using System.Text.Json;
using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Drafts;

namespace ReleaseMgmt.Domain.Runbooks;

/// <summary>
/// REOS-191 (D58): a drafted runbook and rollback plan. The model only proposes; the proposal is advisory, cites the records it came from (the release's template steps and similar past releases), is labelled
/// AI-generated, and is never part of a release until a named person has reviewed and accepted it (the AI decision, audited) and then applies it as a separate human act. After it is applied the release's
/// runbook is still "Draft (AI)" for the Live run until a Rehearsal run has completed. No table is added: a draft is an AiActions row (as for REOS-188), the apply is an audit row plus ordinary RunbookSteps,
/// and rehearsal tracking reads the existing RunbookRuns.
/// </summary>
public static class RunbookDraftGuards
{
    public const string RunbookDraftTrain = "RunbookDraftTrain";
    public const string RunbookDraftRefused = "RunbookDraftRefused";
    public const string RunbookDraftNotADraft = "RunbookDraftNotADraft";
    public const string RunbookDraftInvalid = "RunbookDraftInvalid";           // the plan cannot be applied as it stands (unreadable, a dependency that does not exist, a cycle, a duplicate code)
    public const string RunbookDraftFlagsOpen = "RunbookDraftFlagsOpen";       // flagged steps (no undo path, uncited, unknown source) the reviewer has not acknowledged
    public const string RunbookDraftStale = "RunbookDraftStale";
    public const string RunbookDraftNotAccepted = "RunbookDraftNotAccepted";   // applying (or running) a draft nobody has accepted
    public const string RunbookDraftApplied = "RunbookDraftApplied";
    public const string RunbookDraftHasSteps = "RunbookDraftHasSteps";
    public const string RunbookDraftNoWindow = "RunbookDraftNoWindow";
    public const string RunbookNotRehearsed = "RunbookNotRehearsed";           // a Live run of an AI-drafted runbook before a Rehearsal run has completed
    public const string RunbookUnreviewed = "RunbookUnreviewed";               // a Live run of an AI-drafted runbook that has no accepting human on record
}

public static class RunbookDraftEntity
{
    /// <summary>The audit entity of the apply: <c>EntityType</c>, with the AI action's id as <c>EntityId</c> and <c>Action</c> "Apply". The Live-run rule reads this marker; there is no table for it.</summary>
    public const string AuditType = "RunbookDraft";
    public const string ApplyAction = "Apply";
    public const string Label = "Draft (AI)";
}

public static class RunbookFlagCodes
{
    public const string NoUndoPath = "NoUndoPath";             // a state-changing step with no undo step in the Rollback section
    public const string BadUndo = "BadUndo";                   // names an undo step that does not exist or is not in the Rollback section
    public const string Uncited = DraftFlagCodes.Uncited;
    public const string UnknownSource = DraftFlagCodes.UnknownSource;
    public const string ModelUnsure = DraftFlagCodes.ModelUnsure;
    public const string NoRollbackSection = "NoRollbackSection";   // plan level: state-changing steps and no rollback steps at all
    // Hard faults: the plan cannot be applied until these are fixed (an edit, or drafting again). They are never acknowledged away.
    public const string UnknownDependency = "UnknownDependency";
    public const string DependencyCycle = "DependencyCycle";
    public const string DuplicateCode = "DuplicateCode";
    public const string BadStep = "BadStep";                   // missing code or title, an unknown section, or a duration that is not positive

    public static readonly IReadOnlySet<string> Hard = new HashSet<string> { UnknownDependency, DependencyCycle, DuplicateCode, BadStep };
}

/// <summary>One step as the model proposed it. <c>Offset</c> is minutes from the deployment window start (the same meaning as a template step).</summary>
public sealed record DraftStep(string Code, string Section, string Title, string Instructions, int OffsetMinutes, int DurationMin, IReadOnlyList<string> DependsOn,
    bool ChangesState, string? UndoStep, string? UndoNote, IReadOnlyList<string> Sources, bool Review);

public sealed record RunbookPlan(IReadOnlyList<DraftStep> Steps, string? ParseError)
{
    public bool Readable => ParseError is null;
    public static RunbookPlan Unreadable(string why) => new([], why);
}

public sealed record CheckedStep(DraftStep Step, IReadOnlyList<DraftCitation> Citations, IReadOnlyList<DraftFlag> Flags, bool NeedsUndo)
{
    public bool Flagged => Flags.Count > 0;
    public bool Hard => Flags.Any(f => RunbookFlagCodes.Hard.Contains(f.Code));
}

public sealed record CheckedRunbook(RunbookPlan Plan, IReadOnlyList<CheckedStep> Steps, IReadOnlyList<DraftFlag> PlanFlags)
{
    public int FlaggedCount => Steps.Count(s => s.Flagged) + PlanFlags.Count;
    public bool HasHardFault => !Plan.Readable || Steps.Any(s => s.Hard) || PlanFlags.Any(f => RunbookFlagCodes.Hard.Contains(f.Code));
    /// <summary>The story's list: state-changing steps with no usable undo path.</summary>
    public IReadOnlyList<CheckedStep> Unprotected => [.. Steps.Where(s => s.Flags.Any(f => f.Code is RunbookFlagCodes.NoUndoPath or RunbookFlagCodes.BadUndo))];
    public IReadOnlyDictionary<string, int> FlagTotals => Steps.SelectMany(s => s.Flags).Concat(PlanFlags).GroupBy(f => f.Code).ToDictionary(g => g.Key, g => g.Count());
}

/// <summary>Reads the model's JSON answer. Tolerant of a code fence or a sentence around the object; strict about what is inside. Pure.</summary>
public static class RunbookDraftParser
{
    public static readonly IReadOnlyList<string> Sections = ["PreCheck", "Deploy", "Verify", "Rollback", "Hypercare"];
    public const int MaxSteps = 60;

    public static RunbookPlan Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return RunbookPlan.Unreadable("The draft has no text");
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return RunbookPlan.Unreadable("The draft is not a runbook plan (no JSON object)");
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("steps", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return RunbookPlan.Unreadable("The draft has no steps list");
            if (arr.GetArrayLength() > MaxSteps) return RunbookPlan.Unreadable($"The draft has more than {MaxSteps} steps");
            var steps = new List<DraftStep>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) return RunbookPlan.Unreadable("A step is not an object");
                steps.Add(new DraftStep(
                    Str(e, "code").ToUpperInvariant(), Str(e, "section"), Str(e, "title"), Str(e, "instructions"), Int(e, "offsetMinutes"), Int(e, "durationMin"),
                    List(e, "dependsOn").Select(s => s.ToUpperInvariant()).ToList(), Bool(e, "changesState"),
                    string.IsNullOrWhiteSpace(Str(e, "undoStep")) ? null : Str(e, "undoStep").ToUpperInvariant(), string.IsNullOrWhiteSpace(Str(e, "undoNote")) ? null : Str(e, "undoNote"),
                    List(e, "sources"), Bool(e, "review")));
            }
            return new RunbookPlan(steps, null);
        }
        catch (JsonException ex) { return RunbookPlan.Unreadable("The draft is not valid JSON: " + ex.Message); }
    }

    private static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    private static int Int(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
    private static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static List<string> List(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => (x.GetString() ?? "").Trim()).Where(s => s.Length > 0)] : [];
}

/// <summary>
/// Reads a drafted plan the way a reviewer would. Every step that changes state must have an undo step in the Rollback section, or it is flagged (the story's rule); a step in the Deploy section is treated as
/// state-changing whatever the model said, because the model is the party being checked. Every step must cite a record it was given. Dependencies must exist, must not loop and codes must be unique: those are
/// hard faults, since the plan could not be applied. A plan is never "clean" by assertion. Pure: no clock, no database.
/// </summary>
public static partial class RunbookDraftChecker
{
    [GeneratedRegex("^[A-Z0-9][A-Z0-9-]{0,19}$")] private static partial Regex CodeShape();

    public static CheckedRunbook Check(RunbookPlan plan, IReadOnlyDictionary<string, string> facts)
    {
        if (!plan.Readable) return new CheckedRunbook(plan, [], []);
        var byCode = new Dictionary<string, DraftStep>(StringComparer.Ordinal);
        var dup = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in plan.Steps) if (s.Code.Length > 0 && !byCode.TryAdd(s.Code, s)) dup.Add(s.Code);

        var checkedSteps = new List<CheckedStep>();
        foreach (var s in plan.Steps)
        {
            var flags = new List<DraftFlag>();
            if (!CodeShape().IsMatch(s.Code)) flags.Add(new(RunbookFlagCodes.BadStep, "The step code must be 1 to 20 letters, digits or hyphens"));
            if (s.Title.Length == 0 || s.Title.Length > 200) flags.Add(new(RunbookFlagCodes.BadStep, "The step needs a title of up to 200 characters"));
            if (!RunbookDraftParser.Sections.Contains(s.Section, StringComparer.Ordinal)) flags.Add(new(RunbookFlagCodes.BadStep, $"'{s.Section}' is not a runbook section (PreCheck, Deploy, Verify, Rollback, Hypercare)"));
            if (s.DurationMin <= 0 || s.DurationMin > 7 * 24 * 60) flags.Add(new(RunbookFlagCodes.BadStep, "The planned duration must be a positive number of minutes"));
            if (dup.Contains(s.Code)) flags.Add(new(RunbookFlagCodes.DuplicateCode, $"The code {s.Code} is used by more than one step"));
            foreach (var d in s.DependsOn.Where(d => !byCode.ContainsKey(d))) flags.Add(new(RunbookFlagCodes.UnknownDependency, $"Depends on {d}, which is not a step of this plan"));
            if (s.DependsOn.Contains(s.Code, StringComparer.Ordinal)) flags.Add(new(RunbookFlagCodes.DependencyCycle, "The step depends on itself"));

            var needsUndo = s.Section != "Rollback" && (s.ChangesState || s.Section == "Deploy");
            if (needsUndo)
            {
                if (s.UndoStep is null) flags.Add(new(RunbookFlagCodes.NoUndoPath, "This step changes state and has no undo step. Add a rollback step for it, or accept it knowing it cannot be undone"));
                else if (!byCode.TryGetValue(s.UndoStep, out var undo) || undo.Section != "Rollback")
                    flags.Add(new(RunbookFlagCodes.BadUndo, $"Its undo step {s.UndoStep} is not a step in the Rollback section of this plan"));
            }

            var citations = s.Sources.Distinct(StringComparer.Ordinal).Select(k => new DraftCitation(k, facts.ContainsKey(k))).ToList();
            if (citations.Count == 0) flags.Add(new(RunbookFlagCodes.Uncited, "No source record is cited for this step"));
            foreach (var c in citations.Where(c => !c.Known)) flags.Add(new(RunbookFlagCodes.UnknownSource, $"Cites {c.Key}, which is not one of the records this draft was given"));
            if (s.Review) flags.Add(new(RunbookFlagCodes.ModelUnsure, "The model marked this step for review"));
            checkedSteps.Add(new CheckedStep(s, citations, flags, needsUndo));
        }

        var planFlags = new List<DraftFlag>();
        var cycle = FindCycle(plan.Steps.Where(s => s.Code.Length > 0).GroupBy(s => s.Code).ToDictionary(g => g.Key, g => g.First().DependsOn.Where(byCode.ContainsKey).ToList()));
        if (cycle is not null) planFlags.Add(new(RunbookFlagCodes.DependencyCycle, "Dependencies loop: " + string.Join(" -> ", cycle)));
        if (plan.Steps.Count == 0) planFlags.Add(new(RunbookFlagCodes.BadStep, "The plan has no steps"));
        else if (checkedSteps.Any(c => c.NeedsUndo) && !plan.Steps.Any(s => s.Section == "Rollback"))
            planFlags.Add(new(RunbookFlagCodes.NoRollbackSection, "The plan changes state but has no Rollback section at all"));
        return new CheckedRunbook(plan, checkedSteps, planFlags);
    }

    /// <summary>The first dependency loop, as the codes along it, or null. Iterative-safe sizes only (the plan is capped at 60 steps).</summary>
    public static IReadOnlyList<string>? FindCycle(IReadOnlyDictionary<string, List<string>> graph)
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal);   // 1 visiting, 2 done
        var path = new List<string>();
        IReadOnlyList<string>? Visit(string n)
        {
            state[n] = 1; path.Add(n);
            foreach (var d in graph.TryGetValue(n, out var ds) ? ds : [])
            {
                if (state.TryGetValue(d, out var st)) { if (st == 1) return [.. path.SkipWhile(p => p != d), d]; continue; }
                if (Visit(d) is { } found) return found;
            }
            path.RemoveAt(path.Count - 1); state[n] = 2;
            return null;
        }
        foreach (var n in graph.Keys) if (!state.ContainsKey(n) && Visit(n) is { } c) return c;
        return null;
    }
}

/// <summary>The prompt for the drafted runbook. Versioned: the version goes into the audit trail with every call, so bump it whenever a word here changes.</summary>
public static class RunbookDraftPrompts
{
    public const string Version = "runbook-draft/1";

    public const string System =
        "Task: draft a runbook, including its rollback section, for the release described by the records. You are given numbered source records, each with a key such as TemplateStep:0193abc: the release itself, the " +
        "steps of the template it was made from, and the runbooks and run results of similar past releases. Rules:\n" +
        "1. Reply with one JSON object and nothing else: {\"steps\":[{\"code\":\"P1\",\"section\":\"PreCheck\",\"title\":\"...\",\"instructions\":\"...\",\"offsetMinutes\":-30,\"durationMin\":10," +
        "\"dependsOn\":[\"P0\"],\"changesState\":false,\"undoStep\":null,\"undoNote\":null,\"sources\":[\"TemplateStep:0193abc\"],\"review\":false}]}.\n" +
        "2. section is one of PreCheck, Deploy, Verify, Rollback, Hypercare. offsetMinutes is minutes from the start of the deployment window. durationMin is a positive whole number of minutes. code is a short unique code of letters, digits and hyphens.\n" +
        "3. Every step that changes state (deploys, migrates, switches traffic, flips a flag, deletes or writes data) has changesState true and undoStep set to the code of a step in the Rollback section that reverses it. " +
        "If you cannot name a way to undo it, set undoStep to null: do not invent one. Say in undoNote how it is undone, or why it cannot be.\n" +
        "4. Every step lists in sources the keys of the records it comes from, exactly as given. Use only keys you were given. If a step is worth proposing but you are not sure a record supports it, still cite the record and set review true. If no record supports it, leave it out.\n" +
        "5. Use steps and timings of the template and of similar past releases where they exist; do not invent product names, environments, commands, hosts, people or dates. Where past runs failed a step, add a verification step after it.\n" +
        "6. Plain text only inside the strings: no links, no HTML. You cannot run, approve or schedule anything; a person will review and rehearse this plan before it is used.\n" +
        "7. If the records are too thin to draft anything, reply {\"steps\":[]}.";

    public const string Instruction = "Draft the runbook and rollback plan now, as the JSON object.";
}
