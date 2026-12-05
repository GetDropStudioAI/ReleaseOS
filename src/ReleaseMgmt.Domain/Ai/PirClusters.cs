using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ReleaseMgmt.Domain.Ai;

/// <summary>
/// REOS-192 (D58): recurring causes across post-implementation reviews. It is rules, not a model and not a score: reviews are grouped when they share the same words in what people wrote about the release
/// (the review summary, its actions, failed steps, blockers, known issues and alerts), and every group shows the reviews in it and the words and fields they share, so a person can check it by reading. A group is shown only
/// when at least <c>MinReviews</c> different reviews support it (research: small-sample pattern claims are a risk), and it always says how many. Nothing here reads a table, calls a model or changes a status.
/// </summary>
public static class PirClusterRules
{
    public const string Version = "pir-clusters/1";
    public const int DefaultMinReviews = 3, MinAllowed = 2, MaxAllowed = 50, MaxClusters = 10, MaxDisplayedTerms = 8, MaxEvidencePerReview = 3, MaxExcerpt = 160;
    public const string Label = "Found by matching words in the reviews' own text. Advisory only: a pattern is a prompt to look, not a finding, and no score is used.";

    /// <summary>The fields a review's text comes from, as the person sees them.</summary>
    public const string FieldSummary = "Review summary", FieldAction = "Review action", FieldStep = "Failed step", FieldBlocker = "Blocker", FieldIssue = "Known issue", FieldAlert = "Alert";

    public static readonly string[] AllFields = [FieldSummary, FieldAction, FieldStep, FieldBlocker, FieldIssue, FieldAlert];

    public static string Method(int min) =>
        $"Reviews are grouped when they share the same words in their summary, actions, failed steps, blockers, known issues or alerts. A group appears only when at least {min} reviews share it. Each group lists its reviews and the words that match in each.";
}

/// <summary>One piece of a review's text and where it came from.</summary>
public sealed record PirField(string Name, string Text);

/// <summary>What the clusterer is given for one review that has been held or closed. <c>Link</c> is the page that shows the review.</summary>
public sealed record PirClusterInput(string PirId, string TrainId, string TrainTitle, string Status, string RequiredReason, string Link, IReadOnlyList<PirField> Fields);

/// <summary>A shared word as it appears in one review: the field it is in and the sentence it is from.</summary>
public sealed record PirEvidence(string Term, string Field, string Excerpt);

public sealed record PirClusterMember(string PirId, string TrainId, string TrainTitle, string Status, string RequiredReason, string Link, IReadOnlyList<PirEvidence> Evidence);

/// <param name="Reviews">How many different reviews support the group: always at least the minimum.</param>
/// <param name="SharedTerms">The words every review in the group has (at most <see cref="PirClusterRules.MaxDisplayedTerms"/>); <c>MoreTerms</c> is how many more they share.</param>
/// <param name="SharedFields">The fields in which every review of the group has at least one of the shared words.</param>
/// <param name="CommonReason">The reason the reviews were required, when it is the same for all of them.</param>
public sealed record PirCluster(string Id, int Reviews, IReadOnlyList<string> SharedTerms, int MoreTerms, IReadOnlyList<string> SharedFields, string? CommonReason, string Statement, IReadOnlyList<PirClusterMember> Members);

/// <param name="Reviews">How many reviews were looked at (held or closed, in the workspace and readable by the person).</param>
public sealed record PirClusterResult(DateTime AsOf, int Reviews, int MinReviews, bool Enough, string Message, string Label, string Method, IReadOnlyList<PirCluster> Clusters);

public static class PirClusterer
{
    private static readonly Regex Word = new(@"[a-z][a-z0-9]{2,}", RegexOptions.Compiled);
    private static readonly Regex Sentence = new(@"(?<=[.!?])\s+|\r?\n", RegexOptions.Compiled);

    /// <summary>Words that say nothing about a cause: common English words and the words every review in this tool uses.</summary>
    private static readonly Dictionary<string, bool> Stop = new[]
    {
        "the","and","for","was","were","are","with","that","this","from","have","had","has","not","but","did","does","its","into","onto","then","than","also","after","before","during","while","when","where","which","what","who","why",
        "how","can","could","would","should","will","just","only","all","any","some","more","most","over","under","out","off","our","their","them","they","you","your","one","two","new","old","per","via","due","because","caused",
        "release","review","reviews","post","implementation","step","steps","run","runs","runbook","blocker","blockers","issue","issues","known","action","actions","status","summary","team","failed","failure","fail","fails",
        "need","needs","needed","done","made","make","been","being","got","get","still","again","there","here","about","between","through","no","yes","jira","servicenow","syncengine",
    }.ToDictionary(w => w, _ => true, StringComparer.Ordinal);

    /// <summary>A light, fixed suffix strip so "timeouts" and "timeout" match. It only decides matching; the word shown is the shortest form seen.</summary>
    public static string Stem(string w)
    {
        if (w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal)) return w[..^3];
        if (w.Length > 4 && w.EndsWith("ed", StringComparison.Ordinal)) return w[..^2];
        if (w.Length > 4 && w.EndsWith("es", StringComparison.Ordinal)) return w[..^2];
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal)) return w[..^1];
        return w;
    }

    private sealed class Term
    {
        public readonly Dictionary<string, bool> Pirs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<(string Field, string Excerpt)>> Hits = new(StringComparer.Ordinal);
        public string Shown = "";
        public void Add(string pir, string field, string excerpt, string surface)
        {
            Pirs[pir] = true;
            if (!Hits.TryGetValue(pir, out var l)) Hits[pir] = l = [];
            if (!l.Any(h => h.Field == field)) l.Add((field, excerpt));
            if (Shown.Length == 0 || surface.Length < Shown.Length || (surface.Length == Shown.Length && string.CompareOrdinal(surface, Shown) < 0)) Shown = surface;
        }
    }

    private static string Cut(string s) => s.Length <= PirClusterRules.MaxExcerpt ? s : s[..(PirClusterRules.MaxExcerpt - 1)] + "…";

    public static IReadOnlyList<PirCluster> Cluster(IReadOnlyList<PirClusterInput> inputs, int minReviews, int totalReviews)
    {
        var terms = new Dictionary<string, Term>(StringComparer.Ordinal);
        foreach (var r in inputs)
            foreach (var f in r.Fields)
                foreach (var piece in Sentence.Split(f.Text ?? ""))
                {
                    var excerpt = Cut(string.Join(' ', piece.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
                    if (excerpt.Length == 0) continue;
                    foreach (Match m in Word.Matches(piece.ToLowerInvariant()))
                    {
                        if (Stop.ContainsKey(m.Value)) continue;
                        var stem = Stem(m.Value);
                        if (stem.Length < 3 || Stop.ContainsKey(stem)) continue;
                        if (!terms.TryGetValue(stem, out var t)) terms[stem] = t = new Term();
                        t.Add(r.PirId, f.Name, excerpt, m.Value);
                    }
                }

        var byId = inputs.ToDictionary(i => i.PirId, StringComparer.Ordinal);
        var groups = terms.Where(kv => kv.Value.Pirs.Count >= minReviews)
            .GroupBy(kv => string.Join('|', kv.Value.Pirs.Keys.OrderBy(x => x, StringComparer.Ordinal)));
        var clusters = new List<PirCluster>();
        foreach (var g in groups)
        {
            var stems = g.Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var pirIds = g.First().Value.Pirs.Keys.OrderBy(x => byId[x].TrainTitle, StringComparer.Ordinal).ThenBy(x => x, StringComparer.Ordinal).ToList();
            var shown = stems.Select(s => terms[s].Shown).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var displayed = shown.Take(PirClusterRules.MaxDisplayedTerms).ToList();
            var fields = PirClusterRules.AllFields.Where(f => pirIds.All(p => stems.Any(s => terms[s].Hits[p].Any(h => h.Field == f)))).ToList();
            var reasons = pirIds.Select(p => byId[p].RequiredReason).Distinct(StringComparer.Ordinal).ToList();
            var members = pirIds.Select(p =>
            {
                var i = byId[p];
                var ev = stems.OrderBy(s => s, StringComparer.Ordinal).SelectMany(s => terms[s].Hits[p].Select(h => new PirEvidence(terms[s].Shown, h.Field, h.Excerpt)))
                    .Where(e => displayed.Contains(e.Term)).Take(PirClusterRules.MaxEvidencePerReview).ToList();
                return new PirClusterMember(i.PirId, i.TrainId, i.TrainTitle, i.Status, i.RequiredReason, i.Link, ev);
            }).ToList();
            var id = "K" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', stems))))[..8];
            var statement = $"{pirIds.Count} of {totalReviews} reviews share {(displayed.Count == 1 ? "the word" : "the words")} {string.Join(", ", displayed.Select(t => $"\"{t}\""))}" +
                            (shown.Count > displayed.Count ? $" and {shown.Count - displayed.Count} more" : "") + (fields.Count > 0 ? $", each in the {string.Join(" and the ", fields.Select(f => f.ToLowerInvariant()))}." : ".");
            clusters.Add(new PirCluster(id, pirIds.Count, displayed, shown.Count - displayed.Count, fields, reasons.Count == 1 ? reasons[0] : null, statement, members));
        }
        return [.. clusters.OrderByDescending(c => c.Reviews).ThenByDescending(c => c.SharedTerms.Count + c.MoreTerms).ThenBy(c => c.Id, StringComparer.Ordinal).Take(PirClusterRules.MaxClusters)];
    }

    /// <summary>The whole answer, including the plain-words message when there is nothing to show.</summary>
    public static PirClusterResult Build(IReadOnlyList<PirClusterInput> inputs, int minReviews, DateTime asOf)
    {
        var enough = inputs.Count >= minReviews;
        var clusters = enough ? Cluster(inputs, minReviews, inputs.Count) : [];
        var message = !enough
            ? $"Only {inputs.Count} review{(inputs.Count == 1 ? " has" : "s have")} been held or closed. Recurring causes are shown from {minReviews}, because a pattern in fewer is too likely to be chance."
            : clusters.Count == 0
                ? $"{inputs.Count} reviews were looked at. No cause is shared by {minReviews} or more of them."
                : $"{clusters.Count} recurring cause{(clusters.Count == 1 ? "" : "s")} found in {inputs.Count} reviews, each shared by at least {minReviews}.";
        return new PirClusterResult(asOf, inputs.Count, minReviews, enough, message, PirClusterRules.Label, PirClusterRules.Method(minReviews), clusters);
    }
}
