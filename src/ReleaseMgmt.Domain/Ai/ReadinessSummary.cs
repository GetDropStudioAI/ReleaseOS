using System.Text.RegularExpressions;
using ReleaseMgmt.Domain.Services;

namespace ReleaseMgmt.Domain.Ai;

/// <summary>
/// REOS-189 (D58): the one-page readiness and gate-evidence summary for Governance Officers. The page is built from stored rows by rules (no model): every statement is a <see cref="SummaryClaim"/> that points at the
/// row it came from, and anything that failed is marked <c>Attention</c>. A model may only put the claims into words (<see cref="ReadinessNarrativeCheck"/> holds its answer back when it leaves out an Attention claim or cites
/// a claim that does not exist). Nothing here changes a release or a status.
/// </summary>
public static class ReadinessSummaryRules
{
    public const string Version = "readiness-summary/1";
    public const string Label = "Generated from the release's stored data. Advisory only: it approves and changes nothing, and people decide.";

    public const string Readiness = "Readiness", Gates = "Gates", Risks = "Open risks", Waivers = "Waivers", Evidence = "Evidence", Exceptions = "Exceptions";
    public static readonly string[] Sections = [Readiness, Gates, Risks, Waivers, Evidence, Exceptions];

    public const string Ok = "Ok", Open = "Open", Attention = "Attention";
}

/// <summary>The row a claim comes from. <c>Type</c> is Train, Gate, Blocker, Waiver, Attachment or KnownIssue; <c>Link</c> is the page that shows it (the gate's page for a row that belongs to a gate).</summary>
public sealed record SummaryRef(string Type, string Id, string Link);

/// <param name="Id">A short citation id such as C3. Stable for one set of stored inputs.</param>
/// <param name="State">Ok (met, certified, resolved), Open (not yet met, but nothing has failed) or Attention (failed, late, declined, unmet or missing: never omitted).</param>
public sealed record SummaryClaim(string Id, string Section, string State, string Text, SummaryRef Ref)
{
    public bool IsAttention => State == ReadinessSummaryRules.Attention;
}

public sealed record SummaryCount(string Section, int Total, int Attention);

public sealed record ReadinessSummaryFacts(string TrainId, string Title, string Status, bool Summarised, string? Message, string Target, bool Ready, DateTime AsOf, string InputHash, string Label,
    IReadOnlyList<SummaryCount> Counts, IReadOnlyList<SummaryClaim> Claims)
{
    /// <summary>Set by the service for the retrieval source's workspace check; never serialised.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string WorkspaceId { get; init; } = "";
    public int AttentionCount => Claims.Count(c => c.IsAttention);
}

/// <summary>Reads the stored rows and returns the claims. Implemented in Infrastructure (it reads tables; AI code reads only through this interface).</summary>
public interface IReadinessSummary
{
    Task<ServiceResult<ReadinessSummaryFacts>> GetAsync(string trainId, CancellationToken ct = default);
    /// <summary>The releases of the current workspace that are still open (Planning, Gated, Executing and not archived): what a scheduled run summarises.</summary>
    Task<IReadOnlyList<string>> OpenTrainIdsAsync(CancellationToken ct = default);
}

/// <summary>What the model's wording is checked against before it is shown. A held-back answer leaves the facts page as the summary.</summary>
public static class ReadinessNarrativeCheck
{
    private static readonly Regex Cite = new(@"\[(C\d{1,4})\]", RegexOptions.Compiled);

    public static IReadOnlyList<string> Cited(string? text) => Cite.Matches(text ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Null when the wording is acceptable; otherwise why it was held back. Every Attention claim must be cited, and only existing claims may be cited. Nothing about failures may be left out.</summary>
    public static string? Problem(string? text, IReadOnlyList<SummaryClaim> claims)
    {
        if (string.IsNullOrWhiteSpace(text)) return "The model returned no text.";
        var cited = Cited(text);
        var known = claims.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = cited.Where(c => !known.Contains(c)).ToList();
        if (unknown.Count > 0) return $"It cited {string.Join(", ", unknown)}, which {(unknown.Count == 1 ? "is" : "are")} not in the summary.";
        var left = claims.Where(c => c.IsAttention && !cited.Contains(c.Id)).Select(c => c.Id).ToList();
        if (left.Count > 0) return $"It left out {left.Count} item{(left.Count == 1 ? "" : "s")} that failed or need attention ({string.Join(", ", left)}).";
        return null;
    }
}

public static class ReadinessPrompts
{
    public const string Version = "readiness-summary/1";

    public const string System =
        "You write a one-page summary of a software release's readiness for a Governance Officer, in plain text, from the numbered claims you are given and nothing else. " +
        "Every sentence must cite the claims it rests on in square brackets, for example [C4]. You must mention every claim marked ATTENTION and say plainly that it failed, is late, was declined, is unmet or is missing; " +
        "never leave a failure out, never soften it and never offer a view that the release should go ahead. Do not invent facts, dates, names or numbers. You cannot approve, certify, waive or change anything.";

    public const string Instruction = "Summarise readiness, open risks, waivers, evidence and exceptions for this release in 4 to 8 short sentences, with a claim citation on each. Start with whether the release is ready for its next status move.";
}
